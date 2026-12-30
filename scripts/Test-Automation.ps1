#requires -Version 7.5
# Default target is the demo. -ExpectAccountLocked checks the non-demo host without printing content.
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$PreviewDirectory,
    [switch]$ExpectUnavailable,
    [switch]$ExpectAccountLocked,
    [switch]$ExerciseScope,
    [switch]$CloudOnly,
    [switch]$CalendarOnly,
    [switch]$DesktopOnly,
    [switch]$SubscriptionOnly,
    [switch]$ExerciseLifecycle,
    [switch]$ExerciseDemoApprovals,
    [switch]$ExerciseCodex
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false  # Error exit codes are part of the contract.
$OutputEncoding = [Text.UTF8Encoding]::new($false)
if ($ExpectUnavailable -and $ExpectAccountLocked) { throw 'Choose one host check at a time' }
if ($ExerciseLifecycle -and ($ExerciseScope -or $ExpectUnavailable -or $ExpectAccountLocked)) {
    throw 'Lifecycle tests require a new isolated demo host'
}
if ($ExerciseDemoApprovals -and ($ExpectUnavailable -or $ExpectAccountLocked)) { throw 'Demo approval tests require a new isolated host' }
if ($ExerciseCodex -and ($ExerciseScope -or $ExpectUnavailable -or $ExpectAccountLocked)) { throw 'Codex tests require a new isolated demo host' }
if ($ExerciseScope -and ($ExerciseDemoApprovals -or $ExpectUnavailable -or $ExpectAccountLocked)) { throw 'Scope tests require an isolated host' }
$mode = @(if (!$ExpectAccountLocked) { '--demo' })
$root = Split-Path $PSScriptRoot
$wcal = if ($PreviewDirectory) { (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory 'wcal.exe')).Path }
    else { (Resolve-Path "$root/src/Automation/bin/$Configuration/net10.0-windows/wcal.exe").Path }
$schema = Get-Content "$root/contracts/v1/result.schema.json" -Raw -Encoding utf8
$definitions = (Get-Content "$root/contracts/v1/tools.json" -Raw -Encoding utf8 | ConvertFrom-Json).tools
$readNames = 'system_status','source_list','agenda_list','event_list','event_get','task_list','task_get'
$timeout = [TimeSpan]::FromSeconds(10)

function ConvertTo-WcalJson($Value) {
    ConvertTo-Json -InputObject $Value -Compress -Depth 64
}

function Assert-EquivalentJson([string]$Label, [string]$A, [string]$B) {
    if (![Text.Json.Nodes.JsonNode]::DeepEquals([Text.Json.Nodes.JsonNode]::Parse($A), [Text.Json.Nodes.JsonNode]::Parse($B))) {
        throw "$Label mismatch"
    }
}

function Invoke-WcalRpc([string]$Method, $Parameters) {
    $script:nextId++
    $request = @{ jsonrpc='2.0'; id=$script:nextId; method=$Method; params=$Parameters }
    $mcp.StandardInput.WriteLine((ConvertTo-WcalJson $request))
    $line = $mcp.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult()
    $reply = $line | ConvertFrom-Json -DateKind String
    if ($reply.jsonrpc -ne '2.0' -or $reply.id -ne $script:nextId) { throw "Bad stdio frame for $Method" }
    return $reply
}

function Test-ReadCall([string]$Name, $Arguments, [int]$ExitCode = 0, [string]$ErrorCode = '') {
    $verb = $Name.Split('_')
    $line = (ConvertTo-WcalJson $Arguments) | & $wcal @verb @mode --json --input -
    if ($LASTEXITCODE -ne $ExitCode) { throw "Unexpected CLI exit code $LASTEXITCODE for $Name" }
    if ($line -isnot [string] -or !(Test-Json -Json $line -Schema $schema)) { throw "Invalid CLI output for $Name" }
    $cli = $line | ConvertFrom-Json -DateKind String

    $rpc = Invoke-WcalRpc 'tools/call' @{ name=$Name; arguments=$Arguments }
    $result = $rpc.result
    if ($rpc.error -or $result.isError -ne ($ExitCode -ne 0) -or
        $result.content.Count -ne 1 -or $result.content[0].type -ne 'text') {
        throw "Bad MCP tool result for $Name"
    }
    $structured = ConvertTo-WcalJson $result.structuredContent
    if (!(Test-Json -Json $structured -Schema $schema)) { throw "Invalid MCP output for $Name" }
    Assert-EquivalentJson "$Name text and structuredContent" $result.content[0].text $structured
    if ($ExitCode -ne 0) {
        if ($cli.error.code -ne $ErrorCode -or $result.structuredContent.error.code -ne $ErrorCode) {
            throw "Expected $ErrorCode for $Name on both transports"
        }
    } else {
        if ($cli.data.kind -eq 'upload' -and !$Arguments.uploadId) {
            $other = $result.structuredContent.data
            if ($cli.data.uploadId -eq $other.uploadId -or $cli.data.size -ne $other.size -or
                $cli.data.complete -ne $other.complete) { throw 'Independent scoped upload slots expected' }
        } elseif ($cli.data.kind -eq 'preview') {
            $other = $result.structuredContent.data
            if ($cli.data.previewId -eq $other.previewId) { throw 'Expected independent single-use previews' }
            Assert-EquivalentJson "$Name normalized preview" `
                (ConvertTo-WcalJson ($cli.data | Select-Object -ExcludeProperty previewId,expiresAt)) `
                (ConvertTo-WcalJson ($other | Select-Object -ExcludeProperty previewId,expiresAt))
        } else {
            Assert-EquivalentJson "$Name CLI and MCP data" (ConvertTo-WcalJson $cli.data) (ConvertTo-WcalJson $result.structuredContent.data)
        }
        if ($cli.stale -ne $result.structuredContent.stale) { throw "Inconsistent freshness for $Name" }
        Assert-EquivalentJson "$Name warnings" (ConvertTo-WcalJson $cli.warnings) (ConvertTo-WcalJson $result.structuredContent.warnings)
    }
    return $cli.data
}

$nextId = 0
$start = [Diagnostics.ProcessStartInfo]::new($wcal, 'mcp serve --stdio')
if (!$ExpectAccountLocked) { $start.Arguments += ' --demo' }
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $start.RedirectStandardOutput = $true
$start.StandardInputEncoding = $start.StandardOutputEncoding = $OutputEncoding
$sessionBefore = $env:WCAL_DEMO_SESSION
$desktop = $mcp = $fixture = $null
try {
    if ($ExerciseScope) {
        . "$PSScriptRoot/ScopeChecks.ps1"
        $env:WCAL_DEMO_SESSION = [guid]::NewGuid().ToString('N')
        $fixture = Start-ScopeFixture
        if ($fixture.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult() -ne 'ready') {
            throw 'Scope fixture was not ready'
        }
    }
    if ($ExerciseDemoApprovals -or $ExerciseLifecycle -or $ExerciseCodex) {
        . "$PSScriptRoot/Demo-ApprovalChecks.ps1"
        $env:WCAL_DEMO_SESSION = [guid]::NewGuid().ToString('N')
        $exe = if ($PreviewDirectory) { Join-Path $PreviewDirectory 'WindowsCalendar.exe' }
            else { "$root/src/Desktop/bin/$Configuration/net10.0-windows/WindowsCalendar.exe" }
        $desktop = Start-Process -FilePath (Resolve-Path -LiteralPath $exe).Path -ArgumentList '--demo','--settings' -WindowStyle Hidden -PassThru
        $settings = Find-FixtureWindow 'WindowsCalendar · 设置与布局'
    }
    $mcp = [Diagnostics.Process]::Start($start)
    $init = Invoke-WcalRpc 'initialize' @{
        protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{ name='offline-test'; version='1' }
    }
    if ($init.result.protocolVersion -ne '2025-11-25' -or !$init.result.capabilities.tools) { throw 'MCP initialization failed' }
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $tools = (Invoke-WcalRpc 'tools/list' @{}).result.tools
    if ($ExerciseScope) {
        if ($CloudOnly) { Test-CloudScope }
        elseif ($CalendarOnly) {
            Test-RefusedCreation
            Test-ExtendedCalendar
        }
        elseif ($DesktopOnly) { Test-DesktopScope }
        elseif ($SubscriptionOnly) { Set-FixtureScope desktop 10; Test-SubscriptionScope }
        else { Test-ScopedOperations }
        return
    }
    if ($ExerciseCodex -and !$ExerciseDemoApprovals) {
        $initial = Test-ReadCall 'system_status' @{}
        if ($initial.mode -ne 'demo' -or $initial.access -ne 'read') { throw 'Expected a fresh read-only demo' }
        Switch-FixturePermission
        Test-CodexDemoApproval
        if (!$ExerciseLifecycle) { return }
    }
    if ($ExerciseLifecycle -and !$ExerciseDemoApprovals) {
        . "$PSScriptRoot/LifecycleChecks.ps1"
        Test-DemoLifecycle
        return
    }
    if ($ExpectAccountLocked) {
        if ($tools.Count -ne 1 -or $tools[0].name -ne 'system_status') { throw 'Expected diagnostics only' }
        $status = Test-ReadCall 'system_status' @{}
        if ($status.access -ne 'disabled' -or $status.sources.Count) { throw 'Account access must be disabled' }
        $today = [DateTimeOffset]([DateTime]::Today)
        $null = Test-ReadCall 'source_list' @{} 3 'FORBIDDEN'
        $null = Test-ReadCall 'event_list' @{
            from=$today.ToString('o'); toExclusive=$today.AddDays(1).ToString('o')
        } 3 'FORBIDDEN'
        $null = Test-ReadCall 'task_list' @{state='all'} 3 'FORBIDDEN'
        'Passed account isolation checks via CLI and MCP'
        return
    }
    if ($ExpectUnavailable) {
        if ($tools.Count -ne 1 -or $tools[0].name -ne 'system_status') { throw 'Expected diagnostics only' }
        Test-ReadCall 'system_status' @{} 6 'HOST_UNAVAILABLE'
        'Passed offline demo host failure checks via CLI and MCP'
        return
    }

    $expected = @($definitions | Where-Object name -In $readNames)
    $local = (& $wcal describe --json | ConvertFrom-Json).tools
    Assert-EquivalentJson 'CLI describe' (ConvertTo-WcalJson $definitions) (ConvertTo-WcalJson $local)
    Assert-EquivalentJson 'MCP discovery' (ConvertTo-WcalJson $expected) (ConvertTo-WcalJson $tools)
    $status = Test-ReadCall 'system_status' @{}
    if ($status.access -ne 'read') { throw 'Start an authorized, non-private demo session' }
    $sources = Test-ReadCall 'source_list' @{}
    $today = [DateTimeOffset]::Now.Date
    $tomorrow = $today.AddDays(1)
    $agenda = Test-ReadCall 'agenda_list' @{
        from=$today.ToString('yyyy-MM-dd'); toExclusive=$tomorrow.ToString('yyyy-MM-dd'); timeZone=$status.timeZone
    }
    $events = Test-ReadCall 'event_list' @{
        from=([DateTimeOffset]$today).ToString('o'); toExclusive=([DateTimeOffset]$tomorrow).ToString('o')
    }
    $tasks = Test-ReadCall 'task_list' @{state='all'; query='样书'}
    if (!$events.items.Count -or !$tasks.items.Count -or $agenda.items.id -notcontains $events.items[0].id) {
        throw 'Expected the same demo event in both lists and a task matching the UTF-8 query'
    }
    $appointment = Test-ReadCall 'event_get' @{id=$events.items[0].id}
    $todo = Test-ReadCall 'task_get' @{id=$tasks.items[0].id}
    foreach ($item in $appointment, $todo) {
        if ($item.writable -or $sources.items.id -notcontains $item.sourceId) { throw 'Unexpected permissions or source' }
    }

    Test-ReadCall 'event_get' @{id='missing_demo_record'} 4 'NOT_FOUND'
    Test-ReadCall 'task_list' @{limit=500} 2 'INVALID_INPUT'
    Test-ReadCall 'source_list' @{accountEmail='demo'} 2 'INVALID_INPUT'
    $blocked = Invoke-WcalRpc 'tools/call' @{name='change_apply'; arguments=@{}}
    if (!$blocked.result.isError -or $blocked.result.structuredContent.error.code -ne 'INVALID_INPUT') { throw 'Unexpected write capability' }
    $null = Test-ReadCall 'task_create' @{title='fixture'} 3 'READ_ONLY'
    'Passed 7 demo queries, discovery, error handling and v1 schema checks via CLI and MCP'
    if ($ExerciseDemoApprovals) { Test-DemoApprovals }
    if ($ExerciseCodex) { Test-CodexDemoApproval }
    if ($ExerciseLifecycle) {
        . "$PSScriptRoot/LifecycleChecks.ps1"
        Test-DemoLifecycle
    }
} finally {
    $env:WCAL_DEMO_SESSION = $sessionBefore
    try {
        if ($fixture) {
            $fixture.StandardInput.Close()
            if (!$fixture.WaitForExit(5000)) { $fixture.Kill(); throw 'Scope fixture failed to close' }
            if ($fixture.ExitCode -ne 0) { throw 'Scope fixture failed' }
            $fixture.Dispose()
        }
        if ($desktop) {
            try {
                if (!$desktop.HasExited -and $settings) { Invoke-FixtureButton $settings Exit }
            } finally {
                if (!$desktop.WaitForExit(4500)) { $desktop.Kill() }
                $desktop.Dispose()
            }
        }
    } finally {
        if ($mcp) {
            $mcp.StandardInput.Close()
            if (!$mcp.WaitForExit(3000)) {
                $mcp.Kill()
                throw 'Test MCP process failed to close after EOF'
            }
            if ($mcp.ExitCode -ne 0 -or $mcp.StandardOutput.ReadToEnd()) { throw 'Unexpected MCP output or exit code' }
            $mcp.Dispose()
        }
    }
}
