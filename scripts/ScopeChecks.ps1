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
    Set-FixtureScope work 6
    $visible = Test-ReadCall 'source_list' @{}
    if ($visible.items.Count -ne 1 -or $visible.items[0].id -ne 'work') { throw 'Scope leak' }
    $null = Test-ReadCall 'sync_refresh' @{sourceId='private'} 4 'NOT_FOUND'
    $line = (ConvertTo-WcalJson @{sourceId='work'}) | & $wcal sync refresh @mode --json --input -
    if ($LASTEXITCODE -or !(Test-Json -Json $line -Schema $schema) -or
        ($line | ConvertFrom-Json).data.state -ne 'requested') { throw 'CLI did not request a pull' }
    if ((Test-ReadCall 'sync_refresh' @{}).state -ne 'inProgress' -or
        (Test-ReadCall 'system_status' @{}).sources[0].state -ne 'syncing') { throw 'Duplicate refresh' }
    Set-FixtureScope complete 6
    if ((Test-ReadCall 'system_status' @{}).sources[0].state -ne 'ready') { throw 'Refresh still pending' }
    $null = Test-ReadCall 'sync_refresh' @{} 6 'BUSY'
    $null = Test-ReadCall 'task_list' @{} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id='second'} 4 'NOT_FOUND'
    $null = Test-ReadCall 'event_get' @{id='first'; includeNotes=$true} 3 'FORBIDDEN'
    $range = @{from='2031-01-02T00:00:00Z';toExclusive='2031-01-03T00:00:00Z'}
    $events = Test-ReadCall 'event_list' $range
    if ($events.items.Count -ne 3 -or ($events.items | Where-Object {
        $_.PSObject.Properties['location'] -or $_.PSObject.Properties['notes'] })) { throw 'Unapproved field' }
    $unknown = Test-ReadCall 'event_get' @{id='complex'}
    $none = Test-ReadCall 'event_get' @{id='none'}
    if ($unknown.PSObject.Properties['reminderMinutes'] -or !$none.PSObject.Properties['reminderMinutes'] -or
        $null -ne $none.reminderMinutes -or ($events.items | Where-Object id -eq 'first').reminderMinutes -ne 15) {
        throw 'Ambiguous reminder in scoped read'
    }
    Set-FixtureScope details 8
    $detail = Test-ReadCall 'event_get' @{id='first'; includeNotes=$true}
    if ($detail.notes -ne 'Fixture text' -or $detail.location -ne 'Fixture room') { throw 'Missing authorized detail' }
    $agenda = Test-ReadCall 'agenda_list' @{from='2031-01-02';toExclusive='2031-01-03';timeZone='Etc/UTC'}
    if ($agenda.items.Count -ne 4 -or $detail.reminderMinutes -ne 15 -or
        ($agenda.items | Where-Object id -eq 'complex').PSObject.Properties['reminderMinutes']) {
        throw 'Incomplete or over-broad agenda'
    }
    $task = Test-ReadCall 'task_get' @{id='todo'}
    $unknownTask = Test-ReadCall 'task_get' @{id='uncertain'}
    $disabledTask = Test-ReadCall 'task_get' @{id='disabled'}
    $all = Test-ReadCall 'task_list' @{}
    if ($task.dueDate -ne '2031-01-02' -or ([DateTimeOffset]$task.remindAt).UtcDateTime.Day -ne 1 -or
        $unknownTask.PSObject.Properties['remindAt'] -or !$disabledTask.PSObject.Properties['remindAt'] -or
        $null -ne $disabledTask.remindAt -or $all.items.Count -ne 3 -or
        ($all.items | Where-Object id -eq 'uncertain').PSObject.Properties['remindAt']) {
        throw 'Task deadline and reminder were not independently preserved'
    }
    $null = Test-ReadCall 'task_create' @{title='Fixture'} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id='feed'} 4 'NOT_FOUND'
    $null = Test-ReadCall 'task_get' @{id='sibling'} 4 'NOT_FOUND'
    Set-FixtureScope lists 8
    $lists = @((Test-ReadCall 'source_list' @{}).items | Where-Object sourceType -eq 'taskList')
    $subset = Test-ReadCall 'task_list' @{sourceId='other'}
    if ($lists.Count -ne 2 -or ($lists | Where-Object isDefault).id -ne 'tasks' -or
        (Test-ReadCall 'task_list' @{}).items.Count -ne 4 -or $subset.items.Count -ne 1 -or
        $subset.items[0].id -ne 'sibling') { throw 'Multiple list scope or default mismatch' }
    Set-FixtureScope off 1
    $null = Test-ReadCall 'event_get' @{id='first'} 3 'FORBIDDEN'
    Set-FixtureScope write 16
    $granted = (Test-ReadCall 'source_list' @{}).items
    $calendars = @($granted | Where-Object sourceType -eq 'calendar')
    $calendar = $calendars[0]
    if ($calendars.Count -ne 1 -or $calendar.name -ne '账户 1 · 工作' -or
        $calendar.capabilities -notcontains 'update') { throw 'Expected only the selected writable calendar' }
    $firstDay = [DateTime]::UtcNow.Date.AddDays(-1)
    $lastDay = $firstDay.AddDays(45)
    $seriesRange = @{from=$firstDay.ToString('o');toExclusive=$lastDay.ToString('o');sourceId=$calendar.id}
    $series = (Test-ReadCall 'event_list' $seriesRange).items
    if ($series.Count -ne 3 -or ($series.id | Sort-Object -Unique).Count -ne 3) {
        throw 'Expected three distinct occurrences after one move and one cancellation'
    }
    $origin = [DateTimeOffset]$series[0].when.start
    if ($origin.UtcDateTime.TimeOfDay -ne [TimeSpan]::FromHours(9) -or
        $origin.UtcDateTime.Date -gt $firstDay.AddDays(1)) { throw 'Series start moved' }
    $offsets = 0,11,30
    for ($i=0; $i -lt $series.Count; $i++) {
        $item = $series[$i]
        $startTime = $origin.AddDays($offsets[$i])
        if ($item.writable -or $item.title -ne 'Fixture series' -or $item.sourceId -ne $calendar.id -or
            $item.PSObject.Properties['reminderMinutes'] -or ([DateTimeOffset]$item.when.start) -ne $startTime -or
            ([DateTimeOffset]$item.when.end) -ne $startTime.AddHours(1)) { throw 'Incorrect read-only occurrence' }
    }
    $instance = Test-ReadCall 'event_get' @{id=$series[1].id}
    Assert-EquivalentJson 'Occurrence detail' (ConvertTo-WcalJson $series[1]) (ConvertTo-WcalJson $instance)
    $occurrences = Test-ReadCall 'agenda_list' @{
        from=$firstDay.ToString('yyyy-MM-dd');toExclusive=$lastDay.ToString('yyyy-MM-dd');timeZone='Etc/UTC'
    }
    Assert-EquivalentJson 'Agenda and event occurrences' (ConvertTo-WcalJson $series) `
        (ConvertTo-WcalJson @($occurrences.items | Where-Object kind -eq 'event'))
    $null = Test-ReadCall 'event_update' @{id=$instance.id;ifVersion=$instance.version;patch=@{title='Blocked'}} 4 'NOT_FOUND'
    $null = Test-ReadCall 'event_get' @{id=$instance.id;includeNotes=$true} 3 'FORBIDDEN'
    $pending = Test-ReadCall 'task_create' @{title='Pending before restart'}
    $request = @{requestId=[guid]::NewGuid().ToString();previewId=$pending.previewId}
    if ((Test-ReadCall 'change_apply' $request).state -ne 'awaitingApproval') { throw 'Expected pending approval' }
    Set-FixtureScope reopen 1
    $null = Test-ReadCall 'source_list' @{} 3 'FORBIDDEN'
    Set-FixtureScope replacement 1
    $null = Test-ReadCall 'event_list' $range 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 3 'FORBIDDEN'
    Set-FixtureScope tasks 12
    $restored = (Test-ReadCall 'source_list' @{}).items
    if ($restored.Count -ne 1 -or $restored[0].id -ne ($granted | Where-Object sourceType -eq 'taskList').id -or
        (Test-ReadCall 'change_status' @{requestId=$request.requestId}).state -ne 'cancelled') {
        throw 'Expected only the original task list, without a pending approval'
    }
    Set-FixtureScope calendar 16
    $both = (Test-ReadCall 'source_list' @{}).items
    Assert-EquivalentJson 'Restored sources and field capabilities' `
        (ConvertTo-WcalJson ($granted | Sort-Object id)) (ConvertTo-WcalJson ($both | Sort-Object id))
    Assert-EquivalentJson 'Stable occurrences after restart' (ConvertTo-WcalJson $series) `
        (ConvertTo-WcalJson (Test-ReadCall 'event_list' $seriesRange).items)

    Set-FixtureScope pair 16
    $pair = (Test-ReadCall 'source_list' @{kind='calendar'}).items
    $peer = $pair | Where-Object id -ne $calendar.id
    if ($pair.Count -ne 2 -or ($pair | Where-Object isDefault).id -ne $calendar.id -or
        $peer.name -ne '账户 2 · 工作' -or $peer.capabilities -contains 'update') {
        throw 'Same-name calendars must retain separate labels, defaults and grants'
    }
    $peerRange = $seriesRange.Clone()
    $peerRange.sourceId = $peer.id
    $peerItems = (Test-ReadCall 'event_list' $peerRange).items
    $entry = $peerItems[0]
    if ($peerItems.Count -ne 1 -or $entry.sourceId -ne $peer.id -or $entry.writable -or
        $entry.title -ne 'Peer appointment') { throw 'Cross-account event leak' }
    $peerEdit = @{id=$entry.id;ifVersion=$entry.version;patch=@{title='Peer edit'}}
    $null = Test-ReadCall 'event_update' $peerEdit 4 'NOT_FOUND'
    Set-FixtureScope reopen 1
    Set-FixtureScope tasks 12
    Set-FixtureScope calendar 16
    $restoredPair = (Test-ReadCall 'source_list' @{kind='calendar'}).items
    Assert-EquivalentJson 'Restore both namesakes by ID and independent write scope' `
        (ConvertTo-WcalJson ($pair | Sort-Object id)) (ConvertTo-WcalJson ($restoredPair | Sort-Object id))
    Set-FixtureScope peer 6
    $only = (Test-ReadCall 'source_list' @{}).items
    if ($only.Count -ne 1 -or $only[0].id -ne $peer.id -or (Test-ReadCall 'event_get' @{id=$entry.id}).sourceId -ne $peer.id) {
        throw 'The second calendar must work independently'
    }
    $null = Test-ReadCall 'event_list' $seriesRange 4 'NOT_FOUND'
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 4 'NOT_FOUND'
    $null = Test-ReadCall 'sync_refresh' @{sourceId=$calendar.id} 4 'NOT_FOUND'
    Set-FixtureScope pair-write 16
    $peerResult = Test-ScopedChange 'event_update' $peerEdit 'icloudConfirmed' -ExpectedSource $peer
    if ($peerResult.id -ne $entry.id -or (Test-ReadCall 'event_get' @{id=$entry.id}).title -ne 'Peer edit') {
        throw 'Non-default namesake write missed its original record'
    }
    Assert-EquivalentJson 'Peer edit leaves the default calendar untouched' (ConvertTo-WcalJson $series) `
        (ConvertTo-WcalJson (Test-ReadCall 'event_list' $seriesRange).items)
    Set-FixtureScope empty 16
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 4 'NOT_FOUND'
    $null = Test-ReadCall 'task_create' @{title='Fixture';dueDate='2031-01-02'} 3 'FORBIDDEN'
    $null = Test-ReadCall 'task_delete' @{id='anything';ifVersion='v1'} 3 'FORBIDDEN'
    $created = Test-ScopedChange 'task_create' @{title='Scoped task'} 'outlookSaved'
    $null = Test-ScopedChange 'task_complete' @{id=$created.id;ifVersion=$created.version} 'conflict' 'phone'
    $live = Test-ReadCall 'task_get' @{id=$created.id}
    if ($live.completed -or $live.title -ne 'Phone') { throw 'Stale preview changed a task' }
    $done = Test-ScopedChange 'task_complete' @{id=$live.id;ifVersion=$live.version} 'outlookSaved'
    $null = Test-ScopedChange 'task_reopen' @{id=$done.id;ifVersion=$done.version} 'outlookSaved'
    $day = [DateTime]::Today.AddDays(1).ToString('yyyy-MM-dd')
    $when = @{start=$day+'T09:00:00+08:00';end=$day+'T10:00:00+08:00';timeZone='Asia/Shanghai'}
    $newEvent = Test-ScopedChange 'event_create' @{title='Scoped event';when=$when} 'icloudConfirmed' -ExpectedSource $calendar
    $updated = Test-ScopedChange 'event_update' @{id=$newEvent.id;ifVersion=$newEvent.version;patch=@{location='Studio'}} 'icloudConfirmed'
    $fetched = Test-ReadCall 'event_get' @{id=$updated.id}
    if ($fetched.location -ne 'Studio' -or $fetched.version -ne $updated.version) { throw 'Calendar readback mismatch' }
    $null = Test-ReadCall 'event_get' @{id=$updated.id;includeNotes=$true} 3 'FORBIDDEN'
    Set-FixtureScope off 1
    $null = Test-ReadCall 'change_status' @{requestId=$created.requestId} 3 'FORBIDDEN'
    Set-FixtureScope reopen 1
    Set-FixtureScope calendar 1
    Set-FixtureScope tasks 1
    $null = Test-ReadCall 'source_list' @{} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id=$entry.id} 3 'FORBIDDEN'
    'Passed scoped projection, same-name calendars, recurrence, pull, permission restore, approvals and durable revocation on both adapters without an account'
}

function Test-ScopedChange([string]$Name, $Value, [string]$Expected, [string]$Step='approve', $ExpectedSource=$null) {
    $preview = Test-ReadCall $Name $Value
    if ($preview.approval -ne 'local') { throw 'Missing local approval' }
    if ($ExpectedSource -and ($preview.sourceId -ne $ExpectedSource.id -or $preview.sourceName -ne $ExpectedSource.name)) {
        throw "Wrong calendar label or identity in $Name approval"
    }
    $request = @{requestId=[guid]::NewGuid().ToString();previewId=$preview.previewId}
    $queued = Test-ReadCall 'change_apply' $request
    if ($queued.state -ne 'awaitingApproval') { throw 'Unexpected initial state' }
    Set-FixtureScope $Step 16
    $result = Test-ReadCall 'change_status' @{requestId=$request.requestId}
    if ($result.state -ne $Expected -or (Test-ReadCall 'change_apply' $request).state -ne $Expected) {
        throw "Unverified scoped change for $Name"
    }
    return $result
}
