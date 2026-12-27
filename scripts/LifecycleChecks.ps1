# Every UI operation uses the PID of the newly launched demo.
function Test-FixtureDpi {
    if (!('CalendarFixture.DpiCheck' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace CalendarFixture {
    public static class DpiCheck {
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
        [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
        public static bool IsPerMonitorV2(IntPtr window) =>
            AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(window), new IntPtr(-4));
    }
}
'@
    }
    $panel = Find-FixtureWindow 'WindowsCalendar · 离线演示'
    if ($panel.Current.ProcessId -ne $desktop.Id -or
        ![CalendarFixture.DpiCheck]::IsPerMonitorV2($panel.Current.NativeWindowHandle)) {
        throw 'Expected a per-monitor V2 desktop panel'
    }
}

function Test-FixtureRuntime {
    if (!$PreviewDirectory -or !(Test-Path -LiteralPath (Join-Path $PreviewDirectory 'coreclr.dll'))) { return }
    foreach ($process in $desktop,$mcp) {
        if (!$process -or $process.HasExited) { throw 'Test app was not running' }
        $process.Refresh()
        foreach ($library in 'coreclr.dll','hostpolicy.dll') {
            $loaded = @($process.Modules | Where-Object ModuleName -EQ $library)
            $expected = (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory $library)).Path
            if ($loaded.Count -ne 1 -or $loaded[0].FileName -ne $expected) {
                throw "App did not load the extracted $library"
            }
        }
    }
    'Verified desktop and MCP processes use the bundled runtime'
}

function Switch-FixtureSetting([string]$Name) {
    (Get-FixtureControl $settings $Name).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Start-Sleep -Milliseconds 200
}

function Test-FixtureForwarding {
    $forwarder = Start-Process -FilePath $exe -ArgumentList '--demo','--settings' -WindowStyle Hidden -PassThru
    try {
        if (!$forwarder.WaitForExit(7500) -or $forwarder.ExitCode -ne 0 -or $desktop.HasExited) {
            throw 'Second launch did not forward the settings request'
        }
        $script:settings = Find-FixtureWindow 'WindowsCalendar · 设置与布局'
    } finally {
        if (!$forwarder.HasExited) { $forwarder.Kill() }
        $forwarder.Dispose()
    }
}

function Restart-FixtureHost {
    $original = $desktop
    $script:settings = $null
    $oldWindow = Find-FixtureWindow 'WindowsCalendar · 设置与布局'
    Invoke-FixtureButton $oldWindow Restart
    if (!$original.WaitForExit(6500) -or $original.ExitCode -ne 0) { throw 'Original process did not stop' }
    $rootPath = (Resolve-Path -LiteralPath $exe).Path
    $limit = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $children = @(Get-CimInstance -ClassName Win32_Process -Filter (
            "ParentProcessId = " + $original.Id + " AND Name = 'WindowsCalendar.exe'") |
            Where-Object { $_.ExecutablePath -eq $rootPath -and $_.CommandLine -match '--demo --restart$' })
        if ($children.Count -eq 1) { break }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $limit)
    if ($children.Count -ne 1) { throw 'Expected exactly one replacement from this isolated PID' }
    $replacement = Get-Process -Id $children[0].ProcessId
    if ($replacement.Path -ne $rootPath) { throw 'Replacement process mismatch' }
    # Hold the process handle while it is still alive so ExitCode remains available after shutdown.
    $null = $replacement.Handle
    $script:desktop = $replacement
    $original.Dispose()
    # Wait for the new instance to own its demo pipe before testing forwarding.
    do {
        $answer = & $wcal system status --demo --json | ConvertFrom-Json
        if ($answer.ok -and $answer.data.mode -eq 'demo') { break }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $limit)
    if (!$answer.ok -or $answer.data.mode -ne 'demo') { throw 'No replacement demo host' }
    Test-FixtureForwarding
    Test-FixtureDpi
    Test-FixtureRuntime
}

function Test-DemoLifecycle {
    if ($env:WCAL_DEMO_SESSION -notmatch '^[0-9a-f]{32}$' -or !$desktop -or $desktop.HasExited) {
        throw 'Requires an isolated running demo'
    }
    Test-FixtureForwarding
    Test-FixtureDpi
    Test-FixtureRuntime
    $status = Test-ReadCall 'system_status' @{}
    if ($status.mode -ne 'demo' -or $status.paused) { throw 'Unexpected initial state' }
    if ($status.access -eq 'read') { Switch-FixturePermission }
    if ((Test-ReadCall 'system_status' @{}).access -ne 'write') { throw 'Demo grants not ready' }
    $unapproved = '隔离申请' + [guid]::NewGuid().ToString('N')
    $proposal = Test-ReadCall 'task_create' @{title=$unapproved}
    $request = @{requestId=[guid]::NewGuid().ToString();previewId=$proposal.previewId}
    if ((Test-ReadCall 'change_apply' $request).state -ne 'awaitingApproval') { throw 'Missing pending application' }
    $dialog = Find-FixtureWindow 'WindowsCalendar · 自动化审批'
    Invoke-FixtureButton $dialog Back
    $marker = '隔离草稿' + [guid]::NewGuid().ToString('N')
    Invoke-FixtureButton $settings Editor
    $editor = Find-FixtureWindow 'WindowsCalendar · 日程与待办'
    Invoke-FixtureButton $editor NewTask
    $box = (Get-FixtureControl $editor Subject).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $box.SetValue($marker)
    if ($box.Current.Value -ne $marker) { throw 'Fixture typing failed' }
    Switch-FixtureSetting LockPosition
    $opacity = (Get-FixtureControl $settings OpacityChoice).GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $opacity.SetValue(75)
    Switch-FixtureSetting Through
    if ((Get-FixtureControl $settings Through).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'On') {
        throw 'Cannot enable click-through on fixture panel'
    }
    if ($PreviewDirectory) {
        Invoke-FixtureButton $settings Assistants
        # The guide is owned by Settings. Its UI Automation node is under that window.
        $matchGuide = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty, 'WindowsCalendar · 连接 Codex 与 Dot')
        $guide = $settings.FindFirst([Windows.Automation.TreeScope]::Descendants, $matchGuide)
        if (!$guide) { throw 'Missing owned guide on the preview settings window' }
        $expectedGuide = @{
            Executable = $wcal
            RegisteredName = 'windowscalendar-demo'
            StatusCommand = '.\wcal.exe system status --demo --json'
            Arguments = 'mcp serve --stdio --demo'
        }
        foreach ($field in $expectedGuide.Keys) {
            $value = (Get-FixtureControl $guide $field).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            if (!$value.Current.IsReadOnly -or $value.Current.Value -cne $expectedGuide[$field]) {
                throw "Incorrect assistant instructions in $field"
            }
        }
    }
    Switch-FixtureSetting Pause
    if ($PreviewDirectory) {
        if ($settings.FindFirst([Windows.Automation.TreeScope]::Descendants, $matchGuide) -or
            (Get-FixtureControl $settings Assistants).Current.IsEnabled) { throw 'Paused guide remained accessible' }
        'Passed assistant guide check for the extracted app and hidden paths on pause'
    }
    $paused = Test-ReadCall 'system_status' @{}
    if (!$paused.paused -or $paused.access -ne 'read' -or (Get-FixtureControl $settings AllowChanges).Current.IsEnabled) {
        throw 'Pause did not stop demo write requests'
    }
    $null = Test-ReadCall 'task_create' @{title='fixture'} 3 'READ_ONLY'
    if ((Test-ReadCall 'task_list' @{query=$marker}).items.Count) { throw 'Draft visible to tools' }
    Switch-FixtureSetting Private
    if ((Test-ReadCall 'system_status' @{}).access -ne 'disabled') { throw 'Privacy did not revoke data access' }
    Restart-FixtureHost
    $restored = Test-ReadCall 'system_status' @{}
    if (!$restored.paused -or $restored.access -ne 'disabled' -or
        (Get-FixtureControl $settings LockPosition).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'On') {
        throw 'Restart lost pause, privacy or position lock'
    }
    $opacity = (Get-FixtureControl $settings OpacityChoice).GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $restoredOpacity = $opacity.Current.Value
    $through = (Get-FixtureControl $settings Through).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($restoredOpacity -ne 75 -or $through.Current.ToggleState -ne 'On') { throw 'Panel appearance not restored' }
    Invoke-FixtureButton $settings Reset
    if ((Get-FixtureControl $settings OpacityChoice).GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value -ne 100 -or
        (Get-FixtureControl $settings Through).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'Off' -or
        (Test-ReadCall 'system_status' @{}).access -ne 'disabled') { throw 'Layout reset changed privacy or lost input' }
    Switch-FixtureSetting Private
    Switch-FixtureSetting Pause
    if ((Test-ReadCall 'system_status' @{}).access -ne 'read' -or
        (Test-ReadCall 'task_list' @{query=$marker}).items.Count) { throw 'Restart restored write grants or published a draft' }
    Switch-FixturePermission
    if ((Test-ReadCall 'change_status' @{requestId=$request.requestId}).state -ne 'cancelled' -or
        (Test-ReadCall 'change_apply' $request).state -ne 'cancelled' -or
        (Test-ReadCall 'task_list' @{query=$unapproved}).items.Count) { throw 'Restart resurrected a deferred request' }
    Switch-FixturePermission
    Invoke-FixtureButton $settings Editor
    $editor = Find-FixtureWindow 'WindowsCalendar · 日程与待办'
    $match = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty, '草稿 ' + $marker)
    $draft = $editor.FindFirst([Windows.Automation.TreeScope]::Descendants, $match)
    if (!$draft) { throw 'Cannot recover the original local draft' }
    $draft.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 200
    if ((Get-FixtureControl $editor Subject).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne $marker) {
        throw 'Draft contents not restored'
    }
    Invoke-FixtureButton $editor Save
    if ((Test-ReadCall 'task_list' @{query=$marker}).items.Count -ne 1) { throw 'Save did not produce exactly one task' }
    Invoke-FixtureButton $settings Exit
    if (!$desktop.WaitForExit(6000)) { throw 'Demo is still running' }
    if ($null -eq $desktop.ExitCode) { throw 'Missing exit code from replacement' }
    if ($desktop.ExitCode -ne 0) { throw "Unexpected demo exit code $($desktop.ExitCode)" }
    $null = Test-ReadCall 'system_status' @{} 6 'HOST_UNAVAILABLE'
    'Passed per-monitor DPI, second launch, pause, privacy, lock, opacity, click-through, reset, restart, draft recovery, MCP reconnect, save and exit'
}
