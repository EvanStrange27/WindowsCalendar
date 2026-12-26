#requires -Version 7.5
# Local only. The signing key must already exist in the publisher's Windows user key store.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$KeyName)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path $PSScriptRoot)
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
    $revision = git rev-parse HEAD
    $tag = "v$version"
    function Assert-ReleaseSource {
        if ((git status --porcelain) -or (git branch --show-current) -cne 'main' -or
            (git rev-parse HEAD) -cne $revision -or (git rev-parse "$tag^{commit}") -cne $revision -or
            (git rev-parse origin/main) -cne $revision) { throw 'Expected the clean tagged main commit' }
    }
    Assert-ReleaseSource
    if (![Security.Cryptography.CngKey]::Exists($KeyName)) { throw 'Missing Windows release key' }
    $paths = git ls-tree -r --name-only HEAD
    foreach ($path in $paths) {
        if ($path -cnotmatch '^(?:\.gitignore|\.gitattributes|AGENTS\.md|GLOSSARY\.md|README\.md|global\.json|Directory\.Build\.props|WindowsCalendar\.slnx|(?:contracts|docs|scripts|src|tests|third-party)/[A-Za-z0-9_./-]+(?:\.(?:cs|csproj|xaml|json|ps1|md|html|cjs|mjs|txt|LICENSE)|/LICENSE))$' -or
            $path -match '(?:^|/)(?:bin|obj|private|secrets|logs)/|\.secrets\.|\.local\.') {
            throw "Unreviewed source path $path"
        }
    }
    if ((git ls-tree -r HEAD | Where-Object { $_ -notmatch '^100(?:644|755) blob ' })) {
        throw 'Only regular source files can be distributed'
    }
    $built = $null
    & "$PSScriptRoot/New-Preview.ps1" -Stable -VerifyCodex | ForEach-Object {
        if ($_.PSObject.Properties['Archive']) { $built = $_ } else { $_ }
    }
    Assert-ReleaseSource
    if (!$built -or (Get-FileHash -LiteralPath $built.Archive).Hash -cne $built.SHA256) {
        throw 'Candidate changed after verification'
    }
    $dir = (New-Item -ItemType Directory -Path (Join-Path (Split-Path $built.Archive) 'release')).FullName
    $name = 'WindowsCalendar-win-x64.zip'
    Copy-Item -LiteralPath $built.Archive -Destination "$dir/$name"
    git archive --format=zip "--prefix=WindowsCalendar-$version/" "-o" "$dir/WindowsCalendar-Source.zip" $revision
    $zip = [IO.Compression.ZipFile]::OpenRead("$dir/$name")
    try {
        $files = foreach ($entry in $zip.Entries) {
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            [ordered]@{path=$entry.FullName; bytes=$entry.Length; sha256=$hash}
        }
    } finally { $zip.Dispose() }
    $manifest = [ordered]@{
        schema=1; repository='EvanStrange27/WindowsCalendar'; version=$version; commit=$revision
        architecture='win-x64'; name=$name; bytes=(Get-Item -LiteralPath "$dir/$name").Length
        sha256=$built.SHA256; minUpdater=1; files=$files
    }
    $raw = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 5 -Compress))
    $key = [Security.Cryptography.CngKey]::Open($KeyName)
    try {
        $signer = [Security.Cryptography.RSACng]::new($key)
        try {
            if ($signer.KeySize -lt 3072 -or $key.ExportPolicy -ne 0) { throw 'Unexpected signing key policy' }
            $signature = $signer.SignData($raw, [Security.Cryptography.HashAlgorithmName]::SHA256,
                [Security.Cryptography.RSASignaturePadding]::Pss)
        } finally { $signer.Dispose() }
    } finally { $key.Dispose() }
    [IO.File]::WriteAllBytes("$dir/update.json", $raw)
    [IO.File]::WriteAllBytes("$dir/update.json.sig", $signature)
    $checks = foreach ($file in $name,'WindowsCalendar-Source.zip','update.json','update.json.sig') {
        "$((Get-FileHash -LiteralPath "$dir/$file").Hash)  $file"
    }
    [IO.File]::WriteAllLines("$dir/SHA256SUMS.txt", [string[]]$checks, [Text.Encoding]::ASCII)
    & "$PSScriptRoot/Test-Release.ps1" -Directory $dir -CheckSource
    "Local candidate: $dir"
} finally { Pop-Location }
