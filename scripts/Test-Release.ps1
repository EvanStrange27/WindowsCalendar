#requires -Version 7.5
# Run a trusted copy of this verifier. Never take the key from the downloaded files.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [switch]$CheckSource)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dir = (Resolve-Path -LiteralPath $Directory).Path
$public = 'MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAsA9Aeds/pmkIX9ruPJ7ysmKJp+nPlVysT8h+2VDDXL6tuLJmDLKTxeGMSFop7EAQWR3k0uEPIVdA7SOYxRinySz260MxjPpklmco6Z98DN10qW3JDgd2ao6kKySbRm6qi3tsUt1oIbne8zKXYArBJP78XKfkxbfrB9KQN9J30xa00Zukum3Dx8nod8C90SU5ie5PDjQ/XhYMDU+FOzEWz2dzJPeWvfbis+utiAVHgSRbltHtFvVp4qYtIsiFi+D0OJgPVXaSmL+cma0LZ8JrFwKDzBZh3p6r6Vn+ukRYAAxE5hEjot/AzLgyjKs5vM7sZsABSzPsyFY8gTd8TqhLT66eAOHJEqBg+qBmuSKaAqfAt+k0el8cndcYUoN2nkZqGWO4RW2Y8ljX5LiCmSe2iOI3A2Tak5zBR4NOyPuVNrH/MrbqS6Eb1eaPL9rxwf69x56CT6fRsg6BRWEB+O9wn8c/xX8XW9p4oyGJGfhzVtSBbY0bLdzwfAsZBbOwd/atAgMBAAE='
$key = [Security.Cryptography.RSA]::Create()
try {
    $consumed = 0
    $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($public), [ref]$consumed)
    $bytes = [IO.File]::ReadAllBytes("$dir/update.json")
    if (!$key.VerifyData($bytes, [IO.File]::ReadAllBytes("$dir/update.json.sig"),
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss)) {
        throw 'Invalid manifest signature'
    }
} finally { $key.Dispose() }
$manifest = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$name = 'WindowsCalendar-win-x64.zip'
if ($manifest.repository -cne 'EvanStrange27/WindowsCalendar' -or $manifest.architecture -cne 'win-x64' -or
    $manifest.name -cne $name -or $manifest.schema -ne 1 -or $manifest.commit -cnotmatch '^[a-f0-9]{40}$' -or
    $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.bytes -ne (Get-Item -LiteralPath "$dir/$name").Length -or
    $manifest.sha256 -cne (Get-FileHash -LiteralPath "$dir/$name").Hash) { throw 'Unexpected release or ZIP' }
$checks = foreach ($file in $name,'WindowsCalendar-Source.zip','update.json','update.json.sig') {
    "$((Get-FileHash -LiteralPath "$dir/$file").Hash)  $file"
}
if (($checks -join "|") -cne ((Get-Content -LiteralPath "$dir/SHA256SUMS.txt") -join "|")) {
    throw 'Release checksum mismatch'
}
"Verified manifest signature and package checksums for v$($manifest.version) at $($manifest.commit)"
if (!$CheckSource) { return }
Push-Location (Split-Path $PSScriptRoot)
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
    $revision = git rev-parse "v$version^{commit}"
    if ($manifest.version -cne $version -or $manifest.commit -cne $revision) { throw 'Wrong source tag' }
    $temp = [IO.Path]::GetTempFileName()
    try {
        git archive --format=zip "--prefix=WindowsCalendar-$version/" -o $temp $revision
        if ((Get-FileHash -LiteralPath $temp).Hash -cne (Get-FileHash -LiteralPath "$dir/WindowsCalendar-Source.zip").Hash) {
            throw 'Source archive does not match the tag'
        }
    } finally { Remove-Item -LiteralPath $temp }
    $dotnet = if (Test-Path '.tools/dotnet/dotnet.exe') { (Resolve-Path '.tools/dotnet/dotnet.exe').Path } else { 'dotnet' }
    & $dotnet tests/Updater.Tests/bin/Release/net10.0-windows/Updater.Tests.dll --release-proof $dir $public $revision $version
} finally { Pop-Location }
