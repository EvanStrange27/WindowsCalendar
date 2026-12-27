# Extract local development ZIPs here. Signed drafts are staged by the updater before running the shared suite.
function Assert-CalendarIcons([string]$Directory) {
    # Explorer uses the apphost, while WPF and the notification area use the managed assembly.
    foreach ($file in 'WindowsCalendar.exe', 'WindowsCalendar.dll') {
        $path = Join-Path $Directory $file
        foreach ($size in 16, 24, 32, 48, 64, 96, 128, 256) {
            $icon = [Drawing.Icon]::ExtractIcon($path, 0, $size)
            if (!$icon) { throw "Missing calendar icon in $file" }
            try {
                $image = $icon.ToBitmap()
                try {
                    if ($image.Width -ne $size -or $image.Height -ne $size -or
                        $image.GetPixel(0, 0).A -ne 0 -or
                        $image.GetPixel($size / 2, $size / 4).ToArgb() -ne [Drawing.Color]::FromArgb(255, 56, 60).ToArgb() -or
                        $image.GetPixel($size / 2, $size * 7 / 16).ToArgb() -ne [Drawing.Color]::White.ToArgb()) {
                        throw "Unexpected $size px calendar icon in $file"
                    }
                } finally { $image.Dispose() }
            } finally { $icon.Dispose() }
        }
    }
    'Verified calendar icons in the desktop executable and assembly from 16 to 256 px'
}

function Test-BuiltPreview {
    param(
        [string]$Zip, [string]$Sha, [hashtable]$Files, [string]$Revision, [string]$AppVersion,
        [switch]$WithCodex, [switch]$StartupOnly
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
                if ($name -match '\.(otf|ttf|ttc|otc|woff2?)$') { throw 'Font files must stay outside the preview' }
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
        'Core.dll','Storage.dll','ICloud.dll','OutlookTasks.dll','Updater.dll') {
        if ((Get-Item -LiteralPath "$target/$name").VersionInfo.ProductVersion -cne "$AppVersion+$Revision") {
            throw "Build revision mismatch in $name"
        }
    }
    if ($StartupOnly) {
        # Recheck all package hashes and versions above. Run just startup and any
        # remaining integration checks on this new, isolated local extraction.
        Assert-CalendarIcons $target
        $probe = Start-Process -FilePath "$target/WindowsCalendar.exe" -ArgumentList '--check-installation' -WindowStyle Hidden -PassThru
        if (!$probe.WaitForExit(30000) -or $probe.ExitCode -ne 0) { throw 'Offline installation check failed' }
        $parameters = @('-NoProfile','-File',"$PSScriptRoot/Test-Automation.ps1",
            '-Configuration','Release','-PreviewDirectory',$target)
        pwsh @parameters -ExerciseLifecycle
        pwsh @parameters -ExerciseScope
        . "$PSScriptRoot/LauncherChecks.ps1"
        Test-PreviewLauncher $target
        return
    }
    Test-PackagedApps -Target $target -Work $base -Revision $Revision -AppVersion $AppVersion -WithCodex:$WithCodex
}

function Test-PackagedApps {
    param([string]$Target, [string]$Work, [string]$Revision, [string]$AppVersion, [switch]$WithCodex)
    Assert-CalendarIcons $target
    if ((& "$target/wcal.exe" --version) -cne $AppVersion) { throw 'Inconsistent extracted CLI version' }
    $guide = Get-Content -LiteralPath (Join-Path $target 'Assistants.txt') -Raw -Encoding utf8
    foreach ($command in '.\wcal.exe system status --demo --json',
        'codex mcp add windowscalendar-demo -- $cli mcp serve --stdio --demo',
        'codex mcp add windowscalendar -- $cli mcp serve --stdio',
        'codex mcp remove windowscalendar-demo','system_status','HOST_UNAVAILABLE') {
        if (!$guide.Contains($command)) { throw 'Incomplete assistant guide' }
    }
    "Testing packaged apps at $AppVersion+$Revision"
    $test = (New-Item -ItemType Directory -Path (Join-Path $Work 'check-wpf')).FullName
    foreach ($name in 'Desktop.Tests.dll','Desktop.Tests.runtimeconfig.json','Desktop.Tests.deps.json') {
        Copy-Item -LiteralPath "tests/Desktop.Tests/bin/Release/net10.0-windows/$name" -Destination $test
    }
    # The test host itself uses the build SDK. Only copy the package's application and storage DLLs.
    foreach ($name in 'WindowsCalendar.dll','Core.dll','Storage.dll','ICloud.dll','OutlookTasks.dll','Updater.dll',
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
        . "$PSScriptRoot/BuildChecks.ps1"
        Test-CalendarBuild -Configuration Release -DesktopDirectory $test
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
