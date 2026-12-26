#requires -Version 7.5
[CmdletBinding()]
param([switch]$Download, [switch]$Runtime)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$set = if ($Runtime) { 'runtime' } else { 'windows' }
$feed = New-Item -ItemType Directory -Force (Join-Path $root ".tools/$set-feed")
$packages = Get-Content "$PSScriptRoot/$set-packages.json" -Raw | ConvertFrom-Json
foreach ($pkg in $packages) {
    $id = $pkg.id.ToLowerInvariant()
    $v = $pkg.version
    if ($id -notmatch '^[a-z0-9]+([.-][a-z0-9]+)*$' -or $v -notmatch '^\d+\.\d+\.\d+$' -or
        $pkg.sha512 -notmatch '^[0-9A-F]{128}$') { throw 'Invalid dependency manifest' }
    $name = "$id.$v.nupkg"
    $dest = Join-Path $feed.FullName $name
    if (!(Test-Path -LiteralPath $dest -PathType Leaf)) {
        if (!$Download) {
            $option = if ($Runtime) { ' -Runtime' } else { '' }
            throw "Missing $name. Run pwsh -NoProfile -File scripts/Prepare-Packages.ps1$option -Download once."
        }
        $part = "$dest.$([guid]::NewGuid().ToString('N')).part"
        try {
            Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$v/$name" -OutFile $part -TimeoutSec 90
            if ((Get-FileHash -LiteralPath $part -Algorithm SHA512).Hash -ne $pkg.sha512) {
                throw "Unexpected download hash for $name"
            }
            Move-Item -LiteralPath $part -Destination $dest
        } finally {
            if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part }
        }
    }
    if ((Get-FileHash -LiteralPath $dest -Algorithm SHA512).Hash -ne $pkg.sha512) {
        throw "Local package hash mismatch for $name"
    }
}
$expected = @($packages | ForEach-Object { "$($_.id).$($_.version).nupkg" })
if (Get-ChildItem -LiteralPath $feed.FullName -Force | Where-Object { $_.Name -notin $expected -or $_.LinkType }) {
    throw "Unexpected file in the isolated $set feed"
}
Write-Host "Verified $($packages.Count) $set packages"
