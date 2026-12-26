# Optional self-contained preview. The two checked runtime packs are the only source of bundled files.
function Get-PreviewRuntime {
    param([string]$Stage)
    & "$PSScriptRoot/Prepare-Packages.ps1" -Runtime
    $feed = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../.tools/runtime-feed')).Path
    $packages = Get-Content "$PSScriptRoot/runtime-packages.json" -Raw | ConvertFrom-Json
    $versions = @($packages.version | Sort-Object -Unique)
    if ($versions.Count -ne 1) { throw 'Runtime packs must have a common version' }
    $hashes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $notices = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $libraries = @()
    # Desktop supplies full implementations for three NETCore facade assemblies.
    $overlaps = [Collections.Generic.HashSet[string]]::new(
        [string[]]@('Microsoft.VisualBasic.dll','System.Drawing.dll','WindowsBase.dll'), [StringComparer]::Ordinal)
    $frameworks = 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App'
    foreach ($name in $frameworks) {
        $pack = $packages | Where-Object id -CEQ "$name.Runtime.win-x64"
        if (!$pack) { throw "Missing pack $name" }
        $libraries += "runtimepack.$($pack.id)/$($pack.version)"
        $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $feed "$($pack.id.ToLowerInvariant()).$($pack.version).nupkg"))
        try {
            $reader = [IO.StreamReader]::new($archive.GetEntry('data/RuntimeList.xml').Open())
            try { $list = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
            foreach ($file in $list.FileList.File) {
                if ($file.Path -cnotmatch '^runtimes/win-x64/(?:lib/net10\.0|native)/((?:[a-zA-Z-]+/)?[a-zA-Z0-9_.-]+\.(?:exe|dll))$' -or
                    $file.Type -cnotin 'Managed','Native','Resources') { throw "Unknown runtime asset $($file.Path)" }
                $relative = $Matches[1]
                if ($hashes.ContainsKey($relative) -and ($name -cne 'Microsoft.WindowsDesktop.App' -or
                    !$overlaps.Remove($relative))) { throw "Unexpected runtime collision in $relative" }
                $inputFile = $archive.GetEntry($file.Path).Open()
                try { $hashes[$relative] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($inputFile)) }
                finally { $inputFile.Dispose() }
            }
            $folder = "third-party/Runtime/$name"
            [void][IO.Directory]::CreateDirectory((Join-Path $Stage $folder))
            $texts = if ($name -ceq 'Microsoft.NETCore.App') { 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT' } else { 'LICENSE' }
            foreach ($text in $texts) {
                $entry = $archive.GetEntry($text)
                $path = Join-Path $Stage "$folder/$text"
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $false)
                $notices.Add("$folder/$text", (Get-FileHash -LiteralPath $path).Hash)
            }
        } finally { $archive.Dispose() }
    }
    if ($overlaps.Count -or !$hashes.ContainsKey('coreclr.dll') -or !$hashes.ContainsKey('PresentationFramework.dll')) {
        throw 'Incomplete desktop runtime file list'
    }
    [pscustomobject]@{
        Version=$versions[0]; Frameworks=$frameworks; Libraries=$libraries; Feed=$feed; Files=$hashes; Notices=$notices
    }
}

function Assert-PublishedRuntime {
    param($Runtime, [string]$OutputDirectory, [string]$App, $Dependencies)
    $cfg = (Get-Content -LiteralPath "$OutputDirectory/$App.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    $included = @($cfg.includedFrameworks)
    if ($cfg.framework -or $cfg.frameworks -or $included.Count -ne $Runtime.Frameworks.Count -or
        $Dependencies.runtimeTarget.name -cnotlike '*/win-x64') { throw "Unexpected framework selection for $App" }
    foreach ($framework in $Runtime.Frameworks) {
        $row = @($included | Where-Object name -CEQ $framework)
        if ($row.Count -ne 1 -or $row[0].version -cne $Runtime.Version) { throw "Wrong $framework version in $App" }
    }
    foreach ($library in $Runtime.Libraries) {
        if ($Dependencies.libraries[$library].type -cne 'runtimepack') { throw "Missing $library in $App" }
    }
    foreach ($relative in $Runtime.Files.Keys) {
        $file = Get-Item -LiteralPath (Join-Path $OutputDirectory $relative)
        if ($file.LinkType -or (Get-FileHash -LiteralPath $file.FullName).Hash -cne $Runtime.Files[$relative]) {
            throw "Unexpected $App runtime payload in $relative"
        }
    }
}
