#requires -Version 7.5
# Run a trusted copy of this verifier. Never take the key from the downloaded files.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [switch]$CheckSource, [switch]$VerifyApps)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dir = (Resolve-Path -LiteralPath $Directory).Path
$public = 'MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAsA9Aeds/pmkIX9ruPJ7ysmKJp+nPlVysT8h+2VDDXL6tuLJmDLKTxeGMSFop7EAQWR3k0uEPIVdA7SOYxRinySz260MxjPpklmco6Z98DN10qW3JDgd2ao6kKySbRm6qi3tsUt1oIbne8zKXYArBJP78XKfkxbfrB9KQN9J30xa00Zukum3Dx8nod8C90SU5ie5PDjQ/XhYMDU+FOzEWz2dzJPeWvfbis+utiAVHgSRbltHtFvVp4qYtIsiFi+D0OJgPVXaSmL+cma0LZ8JrFwKDzBZh3p6r6Vn+ukRYAAxE5hEjot/AzLgyjKs5vM7sZsABSzPsyFY8gTd8TqhLT66eAOHJEqBg+qBmuSKaAqfAt+k0el8cndcYUoN2nkZqGWO4RW2Y8ljX5LiCmSe2iOI3A2Tak5zBR4NOyPuVNrH/MrbqS6Eb1eaPL9rxwf69x56CT6fRsg6BRWEB+O9wn8c/xX8XW9p4oyGJGfhzVtSBbY0bLdzwfAsZBbOwd/atAgMBAAE='
if ($VerifyApps) { $CheckSource = $true }
if ((Get-Item -LiteralPath "$dir/update.json").Length -gt 2MB) { throw 'Oversized manifest' }
$bytes = [IO.File]::ReadAllBytes("$dir/update.json")
if (!$CheckSource) {
    # The standalone verifier has no build dependency. Publisher mode delegates signature and ZIP validation to SignedUpdate.
    $key = [Security.Cryptography.RSA]::Create()
    try {
        $consumed = 0
        $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($public), [ref]$consumed)
        if (!$key.VerifyData($bytes, [IO.File]::ReadAllBytes("$dir/update.json.sig"),
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss)) {
            throw 'Invalid manifest signature'
        }
    } finally { $key.Dispose() }
}
$manifest = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$name = 'WindowsCalendar-win-x64.zip'
if ($manifest.repository -cne 'EvanStrange27/WindowsCalendar' -or $manifest.architecture -cne 'win-x64' -or
    $manifest.name -cne $name -or $manifest.schema -ne 1 -or $manifest.commit -cnotmatch '^[a-f0-9]{40}$' -or
    $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.bytes -ne (Get-Item -LiteralPath "$dir/$name").Length -or
    $manifest.sha256 -cnotmatch '^[A-F0-9]{64}$') { throw 'Unexpected release or ZIP' }
$hashes = @{}
$checks = foreach ($file in $name,'WindowsCalendar-Source.zip','update.json','update.json.sig') {
    $hashes[$file] = if ($CheckSource -and $file -eq $name) { $manifest.sha256 }
        else { (Get-FileHash -LiteralPath "$dir/$file").Hash }
    "$($hashes[$file])  $file"
}
if ($manifest.sha256 -cne $hashes[$name] -or ($checks -join "|") -cne ((Get-Content -LiteralPath "$dir/SHA256SUMS.txt") -join "|")) {
    throw 'Release checksum mismatch'
}
if (!$CheckSource) {
    "Verified manifest signature and package checksums for v$($manifest.version) at $($manifest.commit)"
    return
}
Push-Location (Split-Path $PSScriptRoot)
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
    $revision = git rev-parse "v$version^{commit}"
    if ($manifest.version -cne $version -or $manifest.commit -cne $revision) { throw 'Wrong source tag' }
    $temp = [IO.Path]::GetTempFileName()
    try {
        git archive --format=zip "--prefix=WindowsCalendar-$version/" -o $temp $revision -- . ':(exclude)probes/icloud-reminders'
        if ((Get-FileHash -LiteralPath $temp).Hash -cne $hashes['WindowsCalendar-Source.zip']) {
            throw 'Source archive does not match the tag'
        }
    } finally { Remove-Item -LiteralPath $temp }
    $dotnet = if (Test-Path '.tools/dotnet/dotnet.exe') { (Resolve-Path '.tools/dotnet/dotnet.exe').Path } else { 'dotnet' }
    $verifier = 'tests/Updater.Tests/bin/Release/net10.0-windows/Updater.Tests.dll'
    if (!$VerifyApps) {
        & $dotnet $verifier --release-proof $dir $public $revision $version
        return
    }
    if ((git status --porcelain) -or (git rev-parse HEAD) -cne $revision -or
        (Get-Item -LiteralPath $verifier).VersionInfo.ProductVersion -cne "$version+$revision") {
        throw 'Run the single draft verification from the clean tagged build'
    }
    $work = (New-Item -ItemType Directory -Path "artifacts/draft-$([guid]::NewGuid().ToString('N'))").FullName
    $slot = & $dotnet $verifier --release-proof $dir $public $revision $version $work
    if ($slot -isnot [string] -or $slot -cnotmatch '^stage-[0-9a-f]{32}$') { throw 'Missing verified draft' }
    . "$PSScriptRoot/PreviewChecks.ps1"
    Test-PackagedApps -Target (Join-Path $work $slot) -Work $work -Revision $revision -AppVersion $version -WithCodex
    "Passed single draft verification for v$version at $revision"
} finally { Pop-Location }
