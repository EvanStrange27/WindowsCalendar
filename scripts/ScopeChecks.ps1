# Loaded only for -ExerciseScope. The scoped account projection is synthetic and uses a unique demo pipe.
function Start-ScopeFixture {
    $options = [Diagnostics.ProcessStartInfo]::new('dotnet.exe')
    $options.ArgumentList.Add("$root/tests/Desktop.Tests/bin/$Configuration/net10.0-windows/Desktop.Tests.dll")
    $options.ArgumentList.Add('--scope-fixture')
    $options.UseShellExecute = $false
    $options.CreateNoWindow = $true
    $options.RedirectStandardInput = $options.RedirectStandardOutput = $true
    $options.StandardInputEncoding = $options.StandardOutputEncoding = $OutputEncoding
    [Diagnostics.Process]::Start($options)
}

function Set-FixtureScope([string]$Value, [int]$Count) {
    $fixture.StandardInput.WriteLine($Value)
    if ($fixture.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult() -ne 'ok') {
        throw 'Scope update failed'
    }
    if ((Invoke-WcalRpc 'tools/list' @{}).result.tools.Count -ne $Count) { throw 'Stale permissions on live MCP connection' }
}

function Test-ScopedOperations {
    $status = Test-ReadCall 'system_status' @{}
    if ($status.mode -ne 'account' -or $status.access -ne 'disabled' -or $tools.Count -ne 1) { throw 'Not a locked fixture' }
    $null = Test-ReadCall 'source_list' @{} 3 'FORBIDDEN'
    Set-FixtureScope work 5
    $visible = Test-ReadCall 'source_list' @{}
    if ($visible.items.Count -ne 1 -or $visible.items[0].id -ne 'work') { throw 'Scope leak' }
    $null = Test-ReadCall 'task_list' @{} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id='second'} 4 'NOT_FOUND'
    $null = Test-ReadCall 'event_get' @{id='first'; includeNotes=$true} 3 'FORBIDDEN'
    $range = @{from='2031-01-02T00:00:00Z';toExclusive='2031-01-03T00:00:00Z'}
    $events = Test-ReadCall 'event_list' $range
    if ($events.items.Count -ne 1 -or $events.items[0].PSObject.Properties['location'] -or
        $events.items[0].PSObject.Properties['notes']) { throw 'Unapproved field' }
    Set-FixtureScope details 7
    $detail = Test-ReadCall 'event_get' @{id='first'; includeNotes=$true}
    if ($detail.notes -ne 'Fixture text' -or $detail.location -ne 'Fixture room') { throw 'Missing authorized detail' }
    $agenda = Test-ReadCall 'agenda_list' @{from='2031-01-02';toExclusive='2031-01-03';timeZone='Etc/UTC'}
    if ($agenda.items.Count -ne 2) { throw 'Incomplete or over-broad agenda' }
    $null = Test-ReadCall 'task_get' @{id='todo'}
    $null = Test-ReadCall 'task_create' @{title='Fixture'} 3 'FORBIDDEN'
    Set-FixtureScope off 1
    $null = Test-ReadCall 'event_get' @{id='first'} 3 'FORBIDDEN'
    'Passed scoped account projection, field access and revocation on both adapters without an account'
}
