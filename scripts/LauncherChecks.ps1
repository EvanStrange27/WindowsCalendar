# Called only on this invocation's verified local preview or signed draft extraction.
function Test-PreviewLauncher([string]$PreviewDirectory) {
    . "$PSScriptRoot/Demo-ApprovalChecks.ps1"
    if (!('CalendarFixture.TrayCheck' -as [type])) {
        Add-Type -Path "$PSScriptRoot/../tests/Preview/TrayCheck.cs"
    }
    $exe = (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory 'WindowsCalendar.exe')).Path
    $wcal = (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory 'wcal.exe')).Path
    $cmd = Join-Path ([Environment]::SystemDirectory) 'cmd.exe'
    $launcher = Get-Content -LiteralPath (Join-Path $PreviewDirectory 'Start-Demo.cmd')
    if ($launcher.Count -ne 3 -or $launcher[0] -cne '@echo off' -or
        $launcher[1] -cne 'setlocal DisableDelayedExpansion' -or
        $launcher[2] -cne 'start "" "%~dp0WindowsCalendar.exe" --demo') { throw 'Unexpected demo launcher' }

    function Start-LocalDemo {
        $shell = Start-Process -FilePath $cmd -ArgumentList '/d','/c','Start-Demo.cmd' -WorkingDirectory $PreviewDirectory -WindowStyle Hidden -PassThru
        try {
            if (!$shell.WaitForExit(6500) -or $shell.ExitCode -ne 0) { throw 'Demo launcher failed' }
            return $shell.Id
        } finally { $shell.Dispose() }
    }

    function Assert-LocalDemo {
        $answer = & $wcal system status --demo --json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or !$answer.ok -or $answer.data.mode -ne 'demo' -or $answer.data.access -ne 'read') {
            throw 'Expected a live, read-only demo host'
        }
    }

    $previous = $env:WCAL_DEMO_SESSION
    $session = [guid]::NewGuid().ToString('N')
    $data = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'),'WindowsCalendar',"Demo-$session")
    $desktop = $null
    try {
        $env:WCAL_DEMO_SESSION = $session
        $null = New-Item -ItemType Directory -Path $data -ErrorAction Stop
        # Avoid posting a notification to the user's desktop during the hide test.
        '{"HintShown":true}' | Set-Content -LiteralPath (Join-Path $data 'panel.json') -Encoding utf8
        $parent = Start-LocalDemo
        $children = @(Get-CimInstance -ClassName Win32_Process -Filter (
            "ParentProcessId = $parent AND Name = 'WindowsCalendar.exe'") |
            Where-Object { $_.ExecutablePath -eq $exe -and $_.CommandLine -match ' --demo$' })
        if ($children.Count -ne 1) { throw 'Expected a single new demo process from the launcher' }
        $candidate = Get-Process -Id $children[0].ProcessId
        $null = $candidate.Handle
        if ($candidate.Path -ne $exe) { $candidate.Dispose(); throw 'Process identity mismatch' }
        $desktop = $candidate
        $panel = Find-FixtureWindow 'WindowsCalendar · 离线演示'
        Assert-LocalDemo
        $tray = [CalendarFixture.TrayCheck]::new($desktop, $panel.Current.NativeWindowHandle)
        $tray.CheckIcon()
        $tray.ClickAndCheck($false)
        Assert-LocalDemo
        $tray.ClickAndCheck($true)
        $tray.CheckTaskbarCallback()
        $tray.ClickAndCheck($false)
        $null = Start-LocalDemo
        $restored = Find-FixtureWindow 'WindowsCalendar · 离线演示'
        if ($restored.Current.NativeWindowHandle -ne $panel.Current.NativeWindowHandle) { throw 'Wrong restored panel' }
        $tray.CheckIcon()
        Assert-LocalDemo
        . "$PSScriptRoot/LifecycleChecks.ps1"
        Test-FixtureForwarding
        Invoke-FixtureButton $script:settings Exit
        if (!$desktop.WaitForExit(7500) -or $desktop.ExitCode -ne 0) { throw 'Demo did not exit cleanly' }
        $tray.CheckRemoved()
        $PSNativeCommandUseErrorActionPreference = $false
        $offline = & $wcal system status --demo --json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 6 -or $offline.error.code -ne 'HOST_UNAVAILABLE') { throw 'Demo still online after exit' }
        'Passed Start-Demo.cmd, tray registration, hide and restore, taskbar callback, second launch, icon removal and exit'
    } finally {
        $env:WCAL_DEMO_SESSION = $previous
        if ($desktop) {
            if (!$desktop.HasExited) { $desktop.Kill(); $null = $desktop.WaitForExit(5000) }
            $desktop.Dispose()
        }
    }
}
