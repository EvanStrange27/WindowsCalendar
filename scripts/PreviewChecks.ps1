# Invoked only for the locally built development ZIP. No public download or installation.
function Test-BuiltPreview {
    param(
        [string]$Zip, [string]$Sha, [hashtable]$Files, [string]$Revision, [string]$AppVersion,
        [switch]$WithCodex
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}$' -or $Sha -cnotmatch '^[0-9A-F]{64}$' -or !$Files.Count) {
        throw 'Missing local build identity'
    }
    $expectedHashLine = "$Sha  $([IO.Path]::GetFileName($Zip))"
    if ((Get-Content -LiteralPath "$Zip.sha256" -Raw).Trim() -cne $expectedHashLine) { throw 'Local checksum mismatch' }
    $base = (New-Item -ItemType Directory -Path (Join-Path (Split-Path -LiteralPath $Zip) 'extracted')).FullName
    $target = (New-Item -ItemType Directory -Path (Join-Path $base "日历预览 & Demo's")).FullName
    $pending = [Collections.Generic.HashSet[string]]::new([string[]]$Files.Keys, [StringComparer]::Ordinal)
    $stream = [IO.File]::OpenRead($Zip)
    try {
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -cne $Sha) {
            throw 'Archive changed after packaging'
        }
        $stream.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            foreach ($entry in $archive.Entries) {
                $name = $entry.FullName
                if (!$pending.Remove($name) -or $name -cnotmatch '^[a-zA-Z0-9_.-]+(/[a-zA-Z0-9_.-]+)*$' -or
                    ($name.Split('/') | Where-Object { $_ -in '.', '..' }) -or
                    ($entry.ExternalAttributes -band 0x400) -or
                    (($entry.ExternalAttributes -shr 16) -band 0xF000) -notin 0,0x8000) {
                    throw 'Unexpected entry in local ZIP'
                }
                $path = [IO.Path]::GetFullPath((Join-Path $target $name))
                if (!$path.StartsWith($target + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Local ZIP path outside verification directory'
                }
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $false)
                if ((Get-FileHash -LiteralPath $path).Hash -cne $Files[$name]) { throw 'Extracted file differs from build' }
            }
            if ($pending.Count) { throw 'Incomplete extracted preview' }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
    foreach ($name in 'WindowsCalendar.exe','WindowsCalendar.dll','wcal.exe','wcal.dll',
        'Core.dll','Storage.dll','ICloud.dll','OutlookTasks.dll') {
        if ((Get-Item -LiteralPath "$target/$name").VersionInfo.ProductVersion -cne "$AppVersion+$Revision") {
            throw "Build revision mismatch in $name"
        }
    }
    if ((& "$target/wcal.exe" --version) -cne $AppVersion) { throw 'Inconsistent extracted CLI version' }
    $guide = Get-Content -LiteralPath (Join-Path $target 'Assistants.txt') -Raw -Encoding utf8
    foreach ($command in '.\wcal.exe system status --demo --json',
        'codex mcp add windowscalendar-demo -- $cli mcp serve --stdio --demo',
        'codex mcp add windowscalendar -- $cli mcp serve --stdio',
        'codex mcp remove windowscalendar-demo','system_status','HOST_UNAVAILABLE') {
        if (!$guide.Contains($command)) { throw 'Incomplete assistant guide' }
    }
    "Verified $($Files.Count) files at $AppVersion+$Revision"
    $test = (New-Item -ItemType Directory -Path (Join-Path (Split-Path -LiteralPath $Zip) 'check-wpf')).FullName
    foreach ($name in 'Desktop.Tests.dll','Desktop.Tests.runtimeconfig.json','Desktop.Tests.deps.json') {
        Copy-Item -LiteralPath "tests/Desktop.Tests/bin/Release/net10.0-windows/$name" -Destination $test
    }
    # The test host itself uses the build SDK. Only copy the package's application and storage DLLs.
    foreach ($name in 'WindowsCalendar.dll','Core.dll','Storage.dll','ICloud.dll','OutlookTasks.dll',
        'Microsoft.Data.Sqlite.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.provider.winsqlite3.dll') {
        Copy-Item -LiteralPath "$target/$name" -Destination $test
    }
    $oldPath = $env:PATH
    $oldRoot = $env:DOTNET_ROOT
    try {
        if (Test-Path -LiteralPath '.tools/dotnet/dotnet.exe') {
            $env:DOTNET_ROOT = (Resolve-Path -LiteralPath '.tools/dotnet').Path
            $env:PATH = "$env:DOTNET_ROOT;$oldPath"
        }
        dotnet "$test/Desktop.Tests.dll"
        dotnet 'tests/Updater.Tests/bin/Release/net10.0-windows/Updater.Tests.dll' --local-proof $Zip $Sha $Revision $AppVersion
        $arguments = @('-NoProfile','-File',"$PSScriptRoot/Test-Automation.ps1",
            '-Configuration','Release','-PreviewDirectory',$target)
        $modes = @('-ExerciseDemoApprovals','-ExerciseLifecycle')
        if ($WithCodex) { $modes += '-ExerciseCodex' }
        pwsh @arguments @modes
        pwsh @arguments -ExerciseScope
        . "$PSScriptRoot/LauncherChecks.ps1"
        Test-PreviewLauncher $target
    } finally {
        $env:DOTNET_ROOT = $oldRoot
        $env:PATH = $oldPath
    }
}
