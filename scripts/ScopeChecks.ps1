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
    $limit = if ($Value -in 'cloud-confirm','approve','desktop-confirm') { [TimeSpan]::FromSeconds(20) } else { $timeout }
    if ($fixture.StandardOutput.ReadLineAsync().WaitAsync($limit).GetAwaiter().GetResult() -ne 'ok') {
        throw 'Scope update failed'
    }
    $discovered = (Invoke-WcalRpc 'tools/list' @{}).result.tools.Count
    if ($discovered -ne $Count) { throw "Stale permissions after $Value. Expected $Count tools, got $discovered" }
}

function Test-CloudScope {
    Set-FixtureScope cloud 27
    $catalog = (Test-ReadCall 'source_list' @{}).items
    $books = (Test-ReadCall 'source_list' @{kind='noteAccount'}).items
    $tasks = @($catalog | Where-Object sourceType -eq 'taskList')
    if ($books.Count -ne 1 -or $tasks.Count -ne 2 -or $catalog.Count -ne 3) { throw 'Incorrect account projection' }
    $source = $books[0].id
    Set-FixtureScope cloud-notes 7
    $status = Test-ReadCall 'system_status' @{}
    if ($null -ne ($status.sources | Where-Object provider -eq notes).lastRead) { throw 'Borrowed Reminders time' }
    $request = Invoke-WcalRpc 'tools/call' @{name='sync_refresh';arguments=@{sourceId=$source}}
    $read = $request.result.structuredContent
    if (!$read.ok -or $read.data.sourceId -ne $source -or $read.data.state -ne 'requested' -or
        !(Test-Json -Json (ConvertTo-WcalJson $read) -Schema $schema)) { throw 'MCP did not refresh scoped notes' }
    $null = Test-ReadCall 'sync_refresh' @{sourceId=$source} 6 BUSY
    $status = Test-ReadCall 'system_status' @{}
    if (!(($status.sources | Where-Object provider -eq notes).lastRead)) { throw 'Missing verified catalog time' }
    Set-FixtureScope cloud-write 27
    $list = ($tasks | Where-Object name -like 'Projects*').id
    if ($tasks[0].provider -ne 'reminders' -or $books[0].provider -ne 'notes') { throw 'Provider identification' }
    $folder = (Test-ReadCall 'note_folders' @{sourceId=$source}).items[0]
    if (!$folder.isDefault) { throw 'Missing personal folder' }
    $null = Test-ReadCall 'note_list' @{sourceId=$list} 3 FORBIDDEN
    $null = Test-ReadCall 'note_get' @{sourceId='other';id='missing'} 3 FORBIDDEN
    $null = Test-ReadCall 'task_create' @{sourceId=$source;title='No crossover'} 4 TARGET_REQUIRED
    $null = Test-ReadCall 'note_delete' @{sourceId=$source;id='missing';ifVersion='old'} 3 FORBIDDEN
    $null = Test-ReadCall 'task_delete' @{id='missing';ifVersion='old'} 3 FORBIDDEN
    $data = @{sourceId=$source; folderId=$folder.id; title='Test note'; body='First'}
    $null = Test-ReadCall 'file_upload' @{sourceId=$source;name='sample.txt';offset=0;base64='SGk=';final=$true} 3 FORBIDDEN
    $null = Test-ReadCall 'task_create' @{sourceId=$list;title='No tag';tags=@('private')} 3 FORBIDDEN
    $null = Test-ReadCall 'task_list' @{tag='private'} 3 FORBIDDEN
    $null = Test-ReadCall 'reminder_list_get' @{sourceId=$source} 3 FORBIDDEN
    $revoked = Test-ReadCall 'note_create' $data
    Set-FixtureScope cloud-delete 32
    $null = Test-ReadCall 'change_apply' @{previewId=$revoked.previewId;requestId=[guid]::NewGuid().ToString()} 5 PREVIEW_EXPIRED
    function Test-CloudApproval([string]$Name, $Arguments) {
        $preview = Test-ReadCall $Name $Arguments
        $key = [guid]::NewGuid().ToString()
        $apply = @{requestId=$key;previewId=$preview.previewId}
        if ((Test-ReadCall 'change_apply' $apply).state -ne 'awaitingApproval') { throw 'Local approval was skipped' }
        Set-FixtureScope cloud-confirm 32
        $result = Test-ReadCall 'change_status' @{requestId=$key}
        $expected = if ($Name.EndsWith('_delete')) { 'icloudDeleted' } else { 'icloudConfirmed' }
        if ($result.state -ne $expected -or !$result.id -or (Test-ReadCall 'change_apply' $apply).state -ne $expected) {
            throw "No confirmed, replay-safe receipt for $Name"
        }
        return $result
    }
    $initial = Test-ReadCall reminder_list_get @{sourceId=$list}
    if (!$initial.canManage -or $initial.canDelete -or !$initial.canUrgent) { throw 'Default list permissions' }
    $null = Test-ReadCall reminder_list_delete @{sourceId=$list;ifVersion=$initial.version} 3 READ_ONLY
    $newList = Test-CloudApproval reminder_list_create @{sourceId=$list;name='Personal'}
    $rename = Test-CloudApproval reminder_list_update @{sourceId=$newList.id;ifVersion=$newList.version;name='Favorite'}
    $null = Test-ReadCall reminder_list_delete @{sourceId=$newList.id;ifVersion=$newList.version} 5 CONFLICT
    $division = Test-CloudApproval reminder_section_create @{sourceId=$newList.id;ifVersion=$rename.version;name='New section'}
    $fresh = Test-ReadCall reminder_list_get @{sourceId=$newList.id}
    if ($fresh.name -ne 'Favorite' -or $fresh.sections[0].id -ne $division.id -or
        $fresh.sections[0].version -ne $division.version) { throw 'Stale catalog after section creation' }
    $png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwC' + 'AAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
    $image = Test-ReadCall file_upload @{sourceId=$list;name='test.png';base64=$png;offset=0;final=$true}
    $null = Test-ReadCall task_create @{sourceId=$newList.id;title='Blocked';imageUploadId=$image.uploadId} 4 NOT_FOUND
    $entry = @{sourceId=$list;title='Parent';notes='Test';url='https://example.org';priority='high';flagged=$true;
        remindAt='2031-03-01T09:00:00+08:00';urgent=$true;tags=@('Gift','清单');imageUploadId=$image.uploadId;
        location=@{name='Place';lat=0.125;lon=-0.5;radius=100;leaving=$true};repeat='FREQ=WEEKLY;BYDAY=SA'}
    $parent = Test-CloudApproval task_create $entry
    $verify = Test-ReadCall task_get @{id=$parent.id;includeNotes=$true;includeAttachments=$true}
    if (!$verify.urgent -or !$verify.flagged -or !$verify.recurring -or $verify.tags.Count -ne 2 -or
        $verify.imageCount -ne 1 -or $verify.url -ne $entry.url -or $verify.notes -ne 'Test' -or
        $verify.location.lat -ne 0.125 -or !$verify.location.leaving -or $verify.priority -ne 'high' -or
        $verify.editableFields -notcontains 'tags' -or $verify.repeat -ne $entry.repeat) { throw 'Rich reminder readback' }
    $null = Test-ReadCall task_delete @{id=$parent.id;ifVersion=$parent.version} 3 READ_ONLY
    $selection = Test-ReadCall task_list @{tag='gift';parentId=$null}
    if ($selection.items.Count -ne 1 -or $selection.items[0].id -ne $parent.id) { throw 'Tag projection' }
    if ((Test-ReadCall task_list @{tags=@('#gift','missing')}).items.Count -or
        (Test-ReadCall task_list @{tags=@('gift','清单')}).items.Count -ne 1 -or
        (Test-ReadCall task_list @{tags=@('gift','missing');anyTag=$true}).items.Count -ne 1) { throw 'Tag match mode' }
    $null = Test-ReadCall task_list @{anyTag=$true} 2 INVALID_INPUT
    $plain = Test-CloudApproval task_update @{id=$parent.id;ifVersion=$parent.version;patch=@{
        flagged=$false;urgent=$false;tags=@();priority='none';location=$null;url=$null;repeat=$null;dueDate=$null}}
    $child = Test-CloudApproval task_create @{sourceId=$list;title='Child';parentId=$parent.id;parentVersion=$plain.version}
    $latest = Test-ReadCall task_get @{id=$parent.id}
    if (!$latest.hasChildren -or $latest.recurring -or $latest.flagged -or $latest.urgent -or $latest.dueDate -or
        (Test-ReadCall task_list @{parentId=$parent.id}).items[0].id -ne $child.id) { throw 'Parent / child query' }
    $null = Test-ReadCall task_delete @{id=$parent.id;ifVersion=$latest.version} 3 READ_ONLY
    $null = Test-CloudApproval task_delete @{id=$child.id;ifVersion=$child.version}
    $latest = Test-ReadCall task_get @{id=$parent.id}
    $moved = Test-CloudApproval task_move @{id=$latest.id;ifVersion=$latest.version;destinationId=$newList.id}
    $classified = Test-CloudApproval task_section @{id=$moved.id;ifVersion=$moved.version;
        sectionId=$division.id;sectionVersion=$division.version}
    $filtered = Test-ReadCall task_list @{sourceId=$newList.id;sectionId=$division.id}
    if ($filtered.items.Count -ne 1 -or $filtered.items[0].id -ne $moved.id) { throw 'Section filter' }
    $removed = Test-CloudApproval task_section @{id=$moved.id;ifVersion=$classified.version;sectionId=$null}
    $null = Test-CloudApproval task_section @{id=$moved.id;ifVersion=$removed.version;sectionName='Another'}
    $recent = Test-ReadCall reminder_list_get @{sourceId=$newList.id}
    if ($recent.taskCount -ne 1 -or $recent.sections.Count -ne 2 -or !$recent.canDelete) { throw 'List preview' }
    $null = Test-CloudApproval reminder_list_delete @{sourceId=$newList.id;ifVersion=$recent.version}
    $null = Test-ReadCall task_get @{id=$parent.id} 4 NOT_FOUND
    $null = Test-ReadCall reminder_list_get @{sourceId=$newList.id} 3 FORBIDDEN
    Write-Output 'Passed scoped reminder catalogs, tasks, subtasks, sections, recurrence, details and image upload'
    $note = Test-CloudApproval note_create $data
    if ((Test-ReadCall note_list @{sourceId=$source;query='first'}).items.Count -or
        (Test-ReadCall note_list @{sourceId=$source;sort='title';query='first';searchIn='preview';includePreview=$true}).items[0].preview -ne 'First') {
        throw 'Opt-in excerpt search'
    }
    $row = (Test-ReadCall 'note_list' @{sourceId=$source;folderId=$folder.id;query='Test'}).items[0]
    if ($row.id -ne $note.id -or $row.PSObject.Properties['body']) { throw 'Unexpected note projection' }
    $read = @{sourceId=$source;id=$note.id}
    $noteDetail = Test-ReadCall 'note_get' $read
    if ($noteDetail.body -ne 'First' -or !$noteDetail.modified -or !$noteDetail.syncedAt -or
        ([DateTimeOffset]$noteDetail.modified) -ge ([DateTimeOffset]$noteDetail.syncedAt)) { throw 'Note modification and sync times' }
    $update = $read + @{ifVersion=$note.version;patch=@{body='Second'}}
    $edited = Test-CloudApproval note_update $update
    $null = Test-ReadCall 'note_update' $update 5 CONFLICT
    if ((Test-ReadCall 'note_get' $read).body -ne 'Second') { throw 'Stale body' }
    $u = Test-ReadCall 'file_upload' @{sourceId=$source;name='资料.txt';offset=0;base64='SGk=';final=$true}
    $ops = @(
        @{op='check';line=0;done=$false},
        @{op='format';line=0;offset=0;length=3;marks=3;link='https://example.org/doc'},
        @{op='insert';line=1;text=''},
        @{op='table';line=1;cells=@(@('甲','乙'),@('一','二'))},
        @{op='insert';line=2;text=''},
        @{op='file';line=2;uploadId=$u.uploadId}
    )
    $rich = Test-CloudApproval note_update ($read + @{ifVersion=$edited.version;patch=@{edits=$ops}})
    $body = Test-ReadCall 'note_document' ($read + @{ifVersion=$rich.version;includeAttachments=$true})
    $file = $body.paper.objects[1]
    if (!$file.downloadable -or $file.name -ne '资料.txt' -or $file.PSObject.Properties['version'] -or
        $body.paper.objects[0].cells[1][1] -ne '二') {throw 'Invalid document projection'}
    $null = Test-ReadCall 'note_update' ($read + @{ifVersion=$rich.version;patch=@{body='Flatten'}}) 2 INVALID_INPUT
    $edits = @(@{op='resize';object=0;rows=5;columns=3},@{op='cell';object=0;row=4;column=2;text='新行'},
        @{op='cell';object=0;row=1;column=1;text='湖'},@{op='check';line=0;done=$true})
    $changed = Test-CloudApproval note_update ($read + @{ifVersion=$rich.version;patch=@{edits=$edits}})
    $grid = (Test-ReadCall 'note_document' ($read + @{ifVersion=$changed.version})).paper.objects[0]
    if ($grid.kind -ne 'table' -or $grid.readOnly -or $grid.cells.Count -ne 5 -or $grid.cells[0].Count -ne 3 -or
        $grid.cells[0][0] -ne '甲' -or $grid.cells[4][2] -ne '新行') {throw 'Table resize or cell readback failed'}
    $target = Test-CloudApproval note_folder_create @{sourceId=$source;name='资料夹'}
    $moved = Test-CloudApproval note_move ($read + @{ifVersion=$changed.version;folderId=$target.id})
    $fresh = Test-ReadCall 'note_get' ($read + @{includeAttachments=$true})
    if (!$fresh.syncedAt -or !$fresh.pinned -or !$fresh.writable -or $fresh.folderId -ne $target.id -or
        $fresh.attachments[0].id -ne $file.key) {throw 'Missing moved note contents'}
    $call = $read + @{kind='note';ifVersion=$moved.version;fileId=$file.key}
    if ((Test-ReadCall 'file_download' $call).base64 -cne 'SGk=') {throw 'Incorrect note file'}
    $null = Test-CloudApproval note_delete ($read + @{ifVersion=$moved.version})
    $null = Test-ReadCall 'note_get' $read 4 NOT_FOUND
    $bin = (Test-ReadCall 'note_list' @{sourceId=$source;trash=$true}).items[0]
    if ($bin.id -ne $note.id -or !$bin.trash) {throw 'Missing trash row'}
    $restored = Test-CloudApproval note_restore ($read + @{ifVersion=$bin.version;folderId=$folder.id})
    $after = (Test-ReadCall 'note_document' ($read + @{ifVersion=$restored.version})).paper
    if (!$after.lines[0].done -or $after.lines[0].runs[0].marks -ne 3 -or $after.lines[0].runs[0].link -ne 'https://example.org/doc' -or
        $after.objects[0].cells[1][1] -ne '湖' -or $after.objects[0].cells[4][2] -ne '新行' -or $after.objects[1].key -ne $file.key -or
        $after.objects[1].PSObject.Properties['name']) { throw 'Styles, cells or files lost in transit' }
    $multi = ConvertTo-WcalJson @(@{op='insert';line=3;text=('长段' * 5000)})
    $large = [Text.Encoding]::UTF8.GetBytes($multi)
    $a = Test-ReadCall 'file_upload' @{sourceId=$source;name='edit.json';offset=0;final=$false;
        base64=[Convert]::ToBase64String($large,0,24000)}
    $b = Test-ReadCall 'file_upload' @{sourceId=$source;uploadId=$a.uploadId;offset=$a.size;final=$true;
        base64=[Convert]::ToBase64String($large,24000,$large.Length-24000)}
    $bulk = Test-CloudApproval note_update ($read + @{ifVersion=$restored.version;patch=@{editsUploadId=$b.uploadId}})
    $doc = ''
    $index = 0
    do {
        $chunk = Test-ReadCall 'note_document' ($read + @{ifVersion=$bulk.version;offset=$index})
        $doc += $chunk.json
        $index = $chunk.nextOffset
    } while ($null -ne $index)
    $loaded = $doc | ConvertFrom-Json -DateKind String
    if ($loaded.lines[3].runs[0].text -cne ('长段' * 5000) -or $loaded.objects[0].cells[1][1] -ne '湖') {
        throw 'Large structured chunks overwrote an earlier object'
    }
    $null = Test-CloudApproval note_delete ($read + @{ifVersion=$bulk.version})
    $null = Test-ReadCall 'note_get' $read 4 NOT_FOUND
    $item = Test-CloudApproval task_create @{sourceId=$list;title='Test task'}
    $item = Test-CloudApproval task_update @{id=$item.id;ifVersion=$item.version;patch=@{title='Changed'}}
    $item = Test-CloudApproval task_complete @{id=$item.id;ifVersion=$item.version}
    $completed = Test-ReadCall 'task_get' @{id=$item.id}
    if (!$completed.completed -or !$completed.completedAt -or !$completed.writable -or $completed.title -ne 'Changed') { throw 'Reminder update' }
    $item = Test-CloudApproval task_reopen @{id=$item.id;ifVersion=$item.version}
    if ((Test-ReadCall 'task_get' @{id=$item.id}).completedAt) { throw 'Reopened reminder retained a completion time' }
    $null = Test-CloudApproval task_delete @{id=$item.id;ifVersion=$item.version}
    $null = Test-ReadCall 'task_get' @{id=$item.id} 4 NOT_FOUND
    Set-FixtureScope cloud-off 1
    Write-Output 'Passed scoped notes, checklist, table, files, folder, move and restore through CLI and MCP'
    $null = Test-ReadCall 'note_folders' @{sourceId=$source} 3 FORBIDDEN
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
    if ($task.priority -ne 'high' -or $task.PSObject.Properties['myDay'] -or $task.dueDate -ne '2031-01-02' -or ([DateTimeOffset]$task.remindAt).UtcDateTime.Day -ne 1 -or
        $unknownTask.PSObject.Properties['remindAt'] -or !$disabledTask.PSObject.Properties['remindAt'] -or
        $null -ne $disabledTask.remindAt -or $all.items.Count -ne 3 -or
        ($all.items | Where-Object id -eq 'uncertain').PSObject.Properties['remindAt']) {
        throw 'Task deadline and reminder were not independently preserved'
    }
    $null = Test-ReadCall 'task_create' @{title='Fixture'} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id='feed'} 4 'NOT_FOUND'
    $null = Test-ReadCall 'task_get' @{id='sibling'} 4 'NOT_FOUND'
    $null = Test-ReadCall 'task_get' @{id='apple-item'} 4 'NOT_FOUND'
    Set-FixtureScope reminders 8
    $history = (Test-ReadCall task_list @{state='completed'}).items
    if (($history.id -join ',') -cne 'late-done,early-done,date-done,unknown-done' -or
        !$history[0].completedAt -or !$history[1].completedAt -or $history[2].completedAt -or !$history[2].completedDate -or
        $history[3].completedDate -or $history[3].completedAt) { throw 'Cross-list completion order or precision' }
    $flagged = (Test-ReadCall 'task_list' @{smartList='flagged'}).items
    $urgent = (Test-ReadCall 'task_list' @{smartList='urgent';sourceId='apple'}).items
    $dueToday = (Test-ReadCall 'task_list' @{smartList='today';sourceId='apple'}).items
    $planned = (Test-ReadCall 'task_list' @{smartList='scheduled';sourceId='apple'}).items
    if ($flagged.Count -ne 1 -or !$flagged[0].flagged -or $flagged[0].urgent -or $flagged[0].writable -or
        $flagged[0].PSObject.Properties['notes'] -or $urgent.Count -ne 1 -or !$urgent[0].urgent -or
        $urgent[0].flagged -or $flagged[0].version -cne 'revision-a' -or $dueToday.id -notcontains 'apple-item' -or $planned.Count -ne 2 -or
        (Test-ReadCall 'system_status' @{}).sources.provider -notcontains 'reminders') {
        throw 'Reminder smart lists, capabilities or scope mismatch'
    }
    $null = Test-ReadCall 'task_get' @{id='apple-item';includeNotes=$true} 3 'FORBIDDEN'
    Set-FixtureScope lists 8
    if ((Test-ReadCall task_list @{state='completed'}).items.id -contains 'early-done') { throw 'Unauthorized completed reminder' }
    $null = Test-ReadCall 'task_get' @{id='apple-item'} 4 'NOT_FOUND'
    $lists = @((Test-ReadCall 'source_list' @{}).items | Where-Object sourceType -eq 'taskList')
    $subset = Test-ReadCall 'task_list' @{sourceId='other'}
    if ($lists.Count -ne 2 -or ($lists | Where-Object isDefault).id -ne 'tasks' -or
        (Test-ReadCall 'task_list' @{}).items.Count -ne 4 -or $subset.items.Count -ne 1 -or
        $subset.items[0].id -ne 'sibling') { throw 'Multiple list scope or default mismatch' }
    Set-FixtureScope off 1
    $null = Test-ReadCall 'event_get' @{id='first'} 3 'FORBIDDEN'
    Test-DesktopScope
    Test-SubscriptionScope
    Test-CloudScope
    Set-FixtureScope write 17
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
        if ($item.writable -or !$item.recurring -or $item.canEditSeries -or $item.title -ne 'Fixture series' -or $item.sourceId -ne $calendar.id -or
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
    Set-FixtureScope calendar 17
    $both = (Test-ReadCall 'source_list' @{}).items
    Assert-EquivalentJson 'Restored sources and field capabilities' `
        (ConvertTo-WcalJson ($granted | Sort-Object id)) (ConvertTo-WcalJson ($both | Sort-Object id))
    Assert-EquivalentJson 'Stable occurrences after restart' (ConvertTo-WcalJson $series) `
        (ConvertTo-WcalJson (Test-ReadCall 'event_list' $seriesRange).items)

    Set-FixtureScope pair 17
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
    Set-FixtureScope calendar 17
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
    Set-FixtureScope pair-write 17
    $peerResult = Test-ScopedChange 'event_update' $peerEdit 'icloudConfirmed' -ExpectedSource $peer
    if ($peerResult.id -ne $entry.id -or (Test-ReadCall 'event_get' @{id=$entry.id}).title -ne 'Peer edit') {
        throw 'Non-default namesake write missed its original record'
    }
    Assert-EquivalentJson 'Peer edit leaves the default calendar untouched' (ConvertTo-WcalJson $series) `
        (ConvertTo-WcalJson (Test-ReadCall 'event_list' $seriesRange).items)
    Set-FixtureScope empty 17
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 4 'NOT_FOUND'
    $null = Test-ReadCall 'task_create' @{title='Fixture';notes='Blocked'} 3 'FORBIDDEN'
    $null = Test-ReadCall 'task_delete' @{id='anything';ifVersion='v1'} 3 'FORBIDDEN'
    $created = Test-ScopedChange 'task_create' @{title='Scoped task';dueDate='2031-01-02';remindAt='2031-01-01T08:45:00+08:00'} 'outlookSaved'
    $timed = Test-ReadCall 'task_get' @{id=$created.id}
    if ($timed.dueDate -ne '2031-01-02' -or [DateTimeOffset]$timed.remindAt -ne [DateTimeOffset]'2031-01-01T08:45:00+08:00' -or
        $timed.priority -ne 'normal' -or !$timed.writable) { throw 'Dated task readback mismatch' }
    $null = Test-ScopedChange 'task_complete' @{id=$created.id;ifVersion=$created.version} 'conflict' 'phone'
    $live = Test-ReadCall 'task_get' @{id=$created.id}
    if ($live.completed -or $live.title -ne 'Phone') { throw 'Stale preview changed a task' }
    $done = Test-ScopedChange 'task_complete' @{id=$live.id;ifVersion=$live.version} 'outlookSaved'
    $opened = Test-ScopedChange 'task_reopen' @{id=$done.id;ifVersion=$done.version} 'outlookSaved'
    $null = Test-ScopedChange 'task_update' @{id=$opened.id;ifVersion=$opened.version;patch=@{dueDate=$null;remindAt=$null}} 'outlookSaved'
    $cleared = Test-ReadCall 'task_get' @{id=$opened.id}
    if ($null -ne $cleared.dueDate -or $null -ne $cleared.remindAt) { throw 'Cleared task fields revived' }
    $day = [DateTime]::Today.AddDays(1).ToString('yyyy-MM-dd')
    $when = @{start=$day+'T09:00:00+08:00';end=$day+'T10:00:00+08:00';timeZone='Asia/Shanghai'}
    $newEvent = Test-ScopedChange 'event_create' @{title='Scoped event';when=$when} 'icloudConfirmed' -ExpectedSource $calendar
    $instant = @{start=$when.start;timeZone=$when.timeZone}
    $updated = Test-ScopedChange 'event_update' @{id=$newEvent.id;ifVersion=$newEvent.version;patch=@{location='Studio';when=$instant}} 'icloudConfirmed'
    $fetched = Test-ReadCall 'event_get' @{id=$updated.id}
    if ($fetched.when.PSObject.Properties['end'] -or [DateTimeOffset]$fetched.when.start -ne [DateTimeOffset]$instant.start) {
        throw 'Time point readback mismatch'
    }
    if ($fetched.location -ne 'Studio' -or $fetched.version -ne $updated.version) { throw 'Calendar readback mismatch' }
    $lost = Test-ScopedChange 'event_update' @{id=$updated.id;ifVersion=$updated.version;patch=@{location='New studio'}} 'needsReview' 'drop-receipt'
    Set-FixtureScope review-receipt 17
    $confirmed = Test-ReadCall 'change_status' @{requestId=$lost.requestId}
    $again = Test-ReadCall 'event_get' @{id=$updated.id}
    if ($confirmed.state -ne 'icloudConfirmed' -or $confirmed.id -ne $updated.id -or
        $confirmed.version -ne $again.version -or $again.location -ne 'New studio') {
        throw 'Recovered event receipt did not track the original request and verified revision'
    }
    $null = Test-ReadCall 'event_get' @{id=$updated.id;includeNotes=$true} 3 'FORBIDDEN'
    Set-FixtureScope off 1
    $null = Test-ReadCall 'change_status' @{requestId=$created.requestId} 3 'FORBIDDEN'
    Set-FixtureScope reopen 1
    Set-FixtureScope calendar 1
    Set-FixtureScope tasks 1
    $null = Test-ReadCall 'source_list' @{} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id=$instance.id} 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_get' @{id=$entry.id} 3 'FORBIDDEN'
    Test-ScopedAutoApproval
    Test-ExplicitCreation
    Test-RefusedCreation
    Test-ExtendedCalendar
    'Passed scoped projection, same-name calendars, explicit creation on both providers, recurrence, pull, permission restore, automatic changes and deletions, and durable revocation on both adapters without an account'
}

function Test-RefusedCreation {
    Set-FixtureScope creation-tests 17
    $books = (Test-ReadCall source_list @{kind='calendar'}).items
    $target = $books | Where-Object isDefault
    $day = [DateTime]::Today.AddDays(1).ToString('yyyy-MM-dd')
    $fields = @{sourceId=$target.id;title='Instant';when=@{start=$day+'T15:00:00+08:00';timeZone='Asia/Shanghai'};alarms=@(30)}
    $original = Test-ScopedChange event_create $fields conflict refuse-create
    if ($original.version -or $original.detail -notlike '*403*') { throw 'Refusal exposed a fictitious calendar version' }
    Set-FixtureScope missing-create 17
    $receipt = Test-ReadCall change_status @{requestId=$original.requestId}
    if ($receipt.state -ne 'failed' -or $receipt.version -or $receipt.detail -notlike '*草稿*') { throw 'Missing creation draft' }
    $null = Test-ReadCall event_get @{id=$original.id} 4 NOT_FOUND
    $fields.retryOf = $original.requestId
    $null = Test-ReadCall event_create $fields 3 FORBIDDEN
    Set-FixtureScope allow-recovery 17
    $changed = $fields.Clone()
    $changed.alarms = @(20)
    $null = Test-ReadCall event_create $changed 5 CONFLICT
    $changed.sourceId = ($books | Where-Object { !$_.isDefault }).id
    $null = Test-ReadCall event_create $changed 4 NOT_FOUND
    $saved = Test-ScopedChange event_create $fields icloudConfirmed retry-create
    $actual = Test-ReadCall event_get @{id=$original.id}
    if ($saved.id -ne $original.id -or $saved.version -ne $actual.version -or !$actual.writable -or
        $actual.when.end -or $actual.reminderMinutes -ne 30 -or [DateTimeOffset]$actual.when.start -ne [DateTimeOffset]$fields.when.start -or
        (Test-ReadCall change_status @{requestId=$original.requestId}).state -ne 'failed') { throw 'Point retry changed the original receipt or event' }
    $null = Test-ReadCall event_create $fields 5 CONFLICT
}

function Test-ExtendedCalendar {
    Set-FixtureScope calendar-tests 17
    Set-FixtureScope expanded 23
    $sources = (Test-ReadCall source_list @{}).items
    $first = $sources | Where-Object { $_.provider -eq 'icloud' -and $_.isDefault }
    $peer = $sources | Where-Object { $_.provider -eq 'icloud' -and !$_.isDefault }
    $tasks = $sources | Where-Object { $_.provider -eq 'outlook' -and $_.isDefault }
    $other = $sources | Where-Object { $_.provider -eq 'outlook' -and !$_.isDefault }
    $job = Test-ScopedChange task_create @{sourceId=$tasks.id;title='Priority';priority='high';dueDate='2031-01-02'} outlookSaved -ToolCount 23
    $read = Test-ReadCall task_get @{id=$job.id;includeNotes=$true}
    if ($read.notes -ne 'Fixture task notes' -or $read.priority -ne 'high') { throw 'Read one verified task or its priority' }
    $updated = Test-ScopedChange task_update @{id=$job.id;ifVersion=$job.version;patch=@{priority='low'}} outlookSaved -ToolCount 23
    $null = Test-ReadCall task_delete @{id=$job.id;ifVersion=$updated.version}
    $relocated = Test-ScopedChange task_move @{id=$job.id;ifVersion=$updated.version;destinationId=$other.id} outlookSaved -ToolCount 23
    $next = Test-ReadCall task_get @{id=$job.id}
    if ($next.sourceId -ne $other.id -or $next.priority -ne 'low' -or $next.version -ne $relocated.version) { throw 'Outlook move receipt' }
    if ($other.capabilities -notcontains 'delete') { throw 'Same-store permission was not applied' }
    $reverse = @{id=$job.id;ifVersion=$next.version;destinationId=$tasks.id}
    $before = Test-ReadCall task_move $reverse
    Set-FixtureScope pair-write 17
    $null = Test-ReadCall task_move $reverse 3 FORBIDDEN
    $null = Test-ReadCall change_apply @{previewId=$before.previewId;requestId=[guid]::NewGuid().ToString()} 5 PREVIEW_EXPIRED
    Set-FixtureScope expanded 23
    $day = [DateTime]::UtcNow.Date.AddDays(2)
    $when = @{start=$day.AddHours(10).ToString('o');end=$day.AddHours(11).ToString('o');timeZone='Etc/UTC'}
    $inputFields = @{sourceId=$first.id;title='Rich calendar';when=$when;url='https://example.org/events';alarms=@(0,10,60);travelMinutes=15}
    $event = Test-ScopedChange event_create $inputFields icloudConfirmed -ToolCount 23
    $detail = Test-ReadCall event_get @{id=$event.id}
    if (!$detail.writable -or $detail.url -ne $inputFields.url -or $detail.travelMinutes -ne 15 -or
        ($detail.alarms -join ',') -ne '0,10,60') { throw 'Missing event options' }
    $change = Test-ScopedChange event_update @{id=$event.id;ifVersion=$event.version;
        patch=@{url=$null;alarms=@(30);travelMinutes=$null}} icloudConfirmed -ToolCount 23
    $detail = Test-ReadCall event_get @{id=$event.id}
    if ($detail.url -or $detail.travelMinutes -or $detail.reminderMinutes -ne 30) { throw 'Clearing event options' }
    $preview = Test-ReadCall event_duplicate @{id=$event.id;ifVersion=$change.version}
    if ($preview.targetId -ne $event.id -or $preview.ifVersion -ne $change.version) { throw 'Duplicate guard' }
    $moved = Test-ScopedChange event_move @{id=$event.id;ifVersion=$change.version;destinationId=$peer.id} icloudConfirmed -ToolCount 23
    $detail = Test-ReadCall event_get @{id=$event.id}
    if ($detail.sourceId -ne $peer.id -or $detail.version -ne $moved.version -or $detail.reminderMinutes -ne 30) {
        throw 'Wrong move or version after move'
    }
    $null = Test-ReadCall change_apply @{previewId=$preview.previewId;requestId=[guid]::NewGuid().ToString()} 5 CONFLICT
    Write-Output 'Passed scoped Outlook priority, body, list move and rich events including cross-account move'
    Set-FixtureScope series 23
    $range = @{sourceId=$first.id;from=$day.AddDays(-4).ToString('o');toExclusive=$day.AddDays(40).ToString('o')}
    $series = (Test-ReadCall event_list $range).items
    if ($series.Count -ne 3 -or !$series[1].writable -or !$series[1].canEditSeries) { throw 'No editable recurrence' }
    $master = Test-ReadCall event_get @{id=$series[1].id;scope='series'}
    if (!$master.hasExceptions -or $master.scope -ne 'series' -or $master.when.start -ne $series[0].when.start) { throw 'No master' }
    $null = Test-ReadCall event_update @{id=$series[1].id;ifVersion=$series[1].version;patch=@{title='Ambiguous'}} 2 INVALID_INPUT
    $null = Test-ScopedChange event_update @{id=$series[1].id;ifVersion=$series[1].version;scope='occurrence';
        patch=@{title='Only this';alarms=@(20)}} icloudConfirmed -ToolCount 23
    $after = (Test-ReadCall event_list $range).items
    if ($after.Count -ne 3 -or $after[1].title -ne 'Only this' -or $after[1].reminderMinutes -ne 20 -or
        $after[0].title -ne 'Fixture series') { throw 'Occurrence edit changed other dates' }
    $whole = Test-ScopedChange event_update @{id=$after[0].id;ifVersion=$after[0].version;scope='series';
        patch=@{title='Entire series';travelMinutes=10}} icloudConfirmed -ToolCount 23
    $all = (Test-ReadCall event_list $range).items
    if ($all.Count -ne 3 -or $all[0].title -ne 'Entire series' -or $all[1].title -ne 'Only this' -or
        $all[2].travelMinutes -ne 10) { throw 'Series edit lost exceptions or ignored cancellation' }
    $null = Test-ScopedChange event_delete @{id=$all[2].id;ifVersion=$all[2].version;scope='occurrence'} icloudDeleted -ToolCount 23
    if ((Test-ReadCall event_list $range).items.Count -ne 2) { throw 'Occurrence removal failed' }
    Write-Output 'Passed scoped series reads, occurrence edits, series updates preserving exceptions and single-occurrence deletion'
}

function Test-ExplicitCreation {
    Set-FixtureScope target-tests 17
    $all = (Test-ReadCall 'source_list' @{}).items
    $calendar = $all | Where-Object { $_.sourceType -eq 'calendar' -and !$_.isDefault }
    $list = $all | Where-Object { $_.sourceType -eq 'taskList' -and !$_.isDefault }
    $primary = $all | Where-Object { $_.sourceType -eq 'calendar' -and $_.isDefault }
    $tasks = $all | Where-Object { $_.sourceType -eq 'taskList' -and $_.isDefault }
    if ($all.Count -ne 4 -or $calendar.name -ne '账户 2 · 工作' -or $list.name -ne 'Projects' -or
        @($all | Where-Object { $_.capabilities -notcontains 'create' }).Count) {
        throw 'All four authorized sources must support explicit creation'
    }
    $day = [DateTime]::Today
    $when = @{startDate=$day.ToString('yyyy-MM-dd'); endDateExclusive=$day.AddDays(1).ToString('yyyy-MM-dd')}
    if ((Test-ReadCall 'event_create' @{title='Default';when=$when}).sourceId -ne $primary.id -or
        (Test-ReadCall 'task_create' @{title='Default'}).sourceId -ne $tasks.id -or
        (Test-ReadCall 'event_create' @{title='Explicit';when=$when;sourceId=$calendar.id}).sourceId -ne $calendar.id -or
        (Test-ReadCall 'task_create' @{title='Explicit';sourceId=$list.id}).sourceId -ne $list.id) {
        throw 'Defaults should only apply when no source ID is supplied'
    }
    $null = Test-ReadCall 'task_create' @{title='Wrong kind';sourceId=$calendar.id} 4 'TARGET_REQUIRED'
    $null = Test-ReadCall 'event_create' @{title='Missing';when=$when;sourceId='missing'} 4 'TARGET_REQUIRED'
    Set-FixtureScope other-write 17
    $limited = (Test-ReadCall 'source_list' @{}).items
    if (@($limited | Where-Object { ($_.capabilities -contains 'create') -eq $_.isDefault }).Count) {
        throw 'Only non-default destinations should now be writable'
    }
    $null = Test-ReadCall 'task_create' @{title='No fallback'} 4 'TARGET_REQUIRED'
    $null = Test-ReadCall 'event_create' @{title='No fallback';when=$when} 4 'TARGET_REQUIRED'
    $null = Test-ReadCall 'task_create' @{title='Read only';sourceId=$tasks.id} 4 'TARGET_REQUIRED'
    $null = Test-ReadCall 'event_create' @{title='Read only';when=$when;sourceId=$primary.id} 4 'TARGET_REQUIRED'
    $task = Test-ScopedChange 'task_create' @{title='Project task';sourceId=$list.id} 'outlookSaved' -ExpectedSource $list
    $event = Test-ScopedChange 'event_create' @{title='Peer event';sourceId=$calendar.id;when=$when} 'icloudConfirmed' -ExpectedSource $calendar
    if ((Test-ReadCall 'task_get' @{id=$task.id}).sourceId -ne $list.id -or
        (Test-ReadCall 'event_get' @{id=$event.id}).sourceId -ne $calendar.id) {
        throw 'Explicit creation reached a different source'
    }
    Set-FixtureScope check-targets 17
}

function Test-ScopedAutoApproval {
    Set-FixtureScope auto-tests 17
    Set-FixtureScope empty 17
    Set-FixtureScope pair 17
    if ((Test-ReadCall 'system_status' @{}).autoApprove -ne $false) { throw 'Auto-approval must be opt-in' }
    $manual = Test-ReadCall 'task_create' @{title='Before opt-in'}
    $pending = @{requestId=[guid]::NewGuid().ToString(); previewId=$manual.previewId}
    if ($manual.approval -ne 'local' -or (Test-ReadCall 'change_apply' $pending).state -ne 'awaitingApproval') {
        throw 'Expected a manual request before opt-in'
    }
    Set-FixtureScope automatic 17
    if (!(Test-ReadCall 'system_status' @{}).autoApprove -or
        (Test-ReadCall 'change_status' @{requestId=$pending.requestId}).state -ne 'cancelled') {
        throw 'Changing approval mode must not approve prior requests'
    }
    $day = [DateTime]::Today
    $when = @{startDate=$day.ToString('yyyy-MM-dd'); endDateExclusive=$day.AddDays(1).ToString('yyyy-MM-dd')}
    $peer = (Test-ReadCall 'source_list' @{kind='calendar'}).items | Where-Object { !$_.isDefault }
    if (!$peer.id -or $peer.capabilities -contains 'update') { throw 'Unexpected write scope after opt-in' }
    $null = Test-ReadCall 'event_create' @{sourceId=$peer.id; title='Wrong calendar'; when=$when} 4 'TARGET_REQUIRED'
    $null = Test-ReadCall 'event_create' @{title='Unshared field'; when=$when; notes='Private'} 3 'FORBIDDEN'
    $null = Test-ReadCall 'task_delete' @{id='anything'; ifVersion='v1'} 3 'FORBIDDEN'

    # Test-ReadCall sends the CLI request first and replays the same request through MCP.
    $task = Test-ReadCall 'task_create' @{title='Automatic task'}
    $cliRequest = @{requestId=[guid]::NewGuid().ToString(); previewId=$task.previewId}
    if ($task.approval -ne 'preauthorized' -or (Test-ReadCall 'change_apply' $cliRequest).state -ne 'outlookSaved' -or
        (Test-ReadCall 'change_status' @{requestId=$cliRequest.requestId}).state -ne 'outlookSaved') {
        throw 'Automatic CLI request or MCP replay failed'
    }
    # Reverse the order for the calendar and require the identical receipt on both transports.
    $calendarPreview = Test-ReadCall 'event_create' @{title='Automatic event'; when=$when}
    $mcpRequest = @{requestId=[guid]::NewGuid().ToString(); previewId=$calendarPreview.previewId}
    $reply = (Invoke-WcalRpc 'tools/call' @{name='change_apply'; arguments=$mcpRequest}).result
    if ($calendarPreview.approval -ne 'preauthorized' -or $reply.isError -or $reply.structuredContent.data.state -ne 'icloudConfirmed') {
        throw 'Automatic MCP request failed'
    }
    Assert-EquivalentJson 'Automatic MCP request and CLI replay' (ConvertTo-WcalJson $reply.structuredContent.data) `
        (ConvertTo-WcalJson (Test-ReadCall 'change_apply' $mcpRequest))

    $stale = Test-ReadCall 'task_create' @{title='Before opt-out'}
    Set-FixtureScope pair 17
    $null = Test-ReadCall 'change_apply' @{requestId=[guid]::NewGuid().ToString(); previewId=$stale.previewId} 5 'PREVIEW_EXPIRED'
    $manual = Test-ReadCall 'task_create' @{title='After opt-out'}
    $pending = @{requestId=[guid]::NewGuid().ToString(); previewId=$manual.previewId}
    if ((Test-ReadCall 'system_status' @{}).autoApprove -ne $false -or $manual.approval -ne 'local' -or
        (Test-ReadCall 'change_apply' $pending).state -ne 'awaitingApproval') { throw 'Manual approval was not restored' }
    Set-FixtureScope check-auto 17
    Test-ScopedDeletion $cliRequest.requestId $mcpRequest.requestId
}

function Test-ScopedDeletion([string]$TaskCreation, [string]$EventCreation) {
    # Each real undo interval takes ten seconds. Only the synthetic fixture control channel waits.
    $timeout = [TimeSpan]::FromSeconds(30)
    $task = Test-ReadCall 'change_status' @{requestId=$TaskCreation}
    $appointment = Test-ReadCall 'change_status' @{requestId=$EventCreation}
    $taskArgs = @{id=$task.id; ifVersion=$task.version}
    $eventArgs = @{id=$appointment.id; ifVersion=$appointment.version}
    $null = Test-ReadCall 'task_delete' $taskArgs 3 'FORBIDDEN'
    $null = Test-ReadCall 'event_delete' $eventArgs 3 'FORBIDDEN'

    Set-FixtureScope manual-delete 20
    $status = Test-ReadCall 'system_status' @{}
    $manual = Test-ReadCall 'task_delete' $taskArgs
    $pending = @{requestId=[guid]::NewGuid().ToString(); previewId=$manual.previewId}
    if (!$status.autoApprove -or $status.autoApproveDeletes -ne $false -or $manual.approval -ne 'local' -or
        (Test-ReadCall 'change_apply' $pending).state -ne 'awaitingApproval') {
        throw 'Automatic changes must not imply automatic deletion'
    }

    Set-FixtureScope auto-delete 20
    $status = Test-ReadCall 'system_status' @{}
    if ($status.autoApprove -ne $false -or !$status.autoApproveDeletes -or
        (Test-ReadCall 'task_create' @{title='Still manual'}).approval -ne 'local' -or
        (Test-ReadCall 'change_status' @{requestId=$pending.requestId}).state -ne 'cancelled') {
        throw 'Automatic deletion must not affect ordinary changes or approve a prior request'
    }
    $peer = (Test-ReadCall 'source_list' @{kind='calendar'}).items | Where-Object { !$_.isDefault }
    if ($peer.capabilities -notcontains 'update' -or $peer.capabilities -contains 'delete') {
        throw 'Deletion authority leaked to another writable calendar'
    }
    $day = [DateTime]::UtcNow.Date
    $entry = (Test-ReadCall 'event_list' @{
        sourceId=$peer.id; from=$day.ToString('o'); toExclusive=$day.AddDays(1).ToString('o')
    }).items[0]
    $null = Test-ReadCall 'event_delete' @{id=$entry.id; ifVersion=$entry.version} 3 'FORBIDDEN'
    # This pair deliberately shares an identical DAV address. Never move onto the original resource.
    $null = Test-ReadCall event_move ($eventArgs + @{destinationId=$peer.id}) 4 TARGET_REQUIRED
    $null = Test-ReadCall 'task_delete' @{id=$task.id; ifVersion='v999'} 5 'CONFLICT'
    foreach ($kind in 'task','event') {
        $deletion = if ($kind -eq 'task') { $taskArgs } else { $eventArgs }
        $preview = Test-ReadCall "${kind}_delete" $deletion
        if ($preview.approval -ne 'preauthorized' -or $preview.targetId -ne $deletion.id) {
            throw "Wrong automatic deletion preview for $kind"
        }
        $request = @{requestId=[guid]::NewGuid().ToString(); previewId=$preview.previewId}
        if ($kind -eq 'event') {
            $reply = (Invoke-WcalRpc 'tools/call' @{name='change_apply'; arguments=$request}).result
            if ($reply.isError -or $reply.structuredContent.data.state -notin 'checking','queued') {
                throw 'MCP deletion was not scheduled'
            }
        }
        if ((Test-ReadCall 'change_apply' $request).state -notin 'checking','queued') {
            throw 'Unverified deletion reported as final'
        }
        Set-FixtureScope run-delete 20
        $expected = if ($kind -eq 'task') { 'outlookDeleted' } else { 'icloudDeleted' }
        $receipt = Test-ReadCall 'change_status' @{requestId=$request.requestId}
        if ($receipt.state -ne $expected -or $receipt.id -ne $deletion.id -or $receipt.PSObject.Properties['version']) {
            throw "Incorrect verified deletion receipt for $kind"
        }
        Assert-EquivalentJson 'Deletion replay' (ConvertTo-WcalJson $receipt) `
            (ConvertTo-WcalJson (Test-ReadCall 'change_apply' $request))
        $null = Test-ReadCall "${kind}_get" @{id=$deletion.id} 4 'NOT_FOUND'
    }
    Set-FixtureScope check-deletes 20
    Set-FixtureScope pair 17
    $null = Test-ReadCall 'event_delete' $eventArgs 3 'FORBIDDEN'
}

function Test-ScopedChange([string]$Name, $Value, [string]$Expected, [string]$Step='approve', $ExpectedSource=$null, [int]$ToolCount=17) {
    $preview = Test-ReadCall $Name $Value
    if ($preview.approval -ne 'local') { throw 'Missing local approval' }
    if ($ExpectedSource -and ($preview.sourceId -ne $ExpectedSource.id -or $preview.sourceName -ne $ExpectedSource.name)) {
        throw "Wrong calendar label or identity in $Name approval"
    }
    $request = @{requestId=[guid]::NewGuid().ToString();previewId=$preview.previewId}
    $queued = Test-ReadCall 'change_apply' $request
    if ($queued.state -ne 'awaitingApproval') { throw 'Unexpected initial state' }
    Set-FixtureScope $Step $ToolCount
    $result = Test-ReadCall 'change_status' @{requestId=$request.requestId}
    if ($result.state -ne $Expected -or (Test-ReadCall 'change_apply' $request).state -ne $Expected) {
        throw "Unverified scoped change for $Name $($Value.scope). Expected $Expected, received $($result.state)"
    }
    return $result
}

function Submit-LocalPreview($Preview, [string]$Outcome, [string]$Step, [int]$Count) {
    $manual = $Step -ne 'desktop-drain'
    $expected = if ($manual) { 'local' } else { 'preauthorized' }
    if ($Preview.approval -ne $expected) { throw 'Unexpected local approval policy' }
    $apply = @{previewId=$Preview.previewId;requestId=[guid]::NewGuid().ToString()}
    $phase = (Test-ReadCall change_apply $apply).state
    if ($phase -ne $(if ($manual) { 'awaitingApproval' } else { 'checking' })) { throw "Incorrect phase $phase" }
    Set-FixtureScope $Step $Count
    $receipt = Test-ReadCall change_status @{requestId=$apply.requestId}
    if ($receipt.state -ne $Outcome -or (Test-ReadCall change_apply $apply).state -ne $Outcome) {
        throw "Unverified local action $($Preview.action) $($receipt.state)"
    }
    return $receipt
}

function Test-DesktopScope {
    Set-FixtureScope desktop 10
    $null = Test-ReadCall source_list @{} 3 FORBIDDEN
    $null = Test-ReadCall calendar_display @{ifVersion='v1';sourceIds=@('none');visible=$false} 3 FORBIDDEN
    $null = Test-ReadCall app_configure @{ifVersion='v1';patch=@{autoApprove=$true}} 2 INVALID_INPUT
    $start = Test-ReadCall app_settings @{}
    if ($start.automatic -or !$start.visible -or $start.openWindows.Count -or $start.visibleSources.Count) {
        throw 'Unexpected initial local options'
    }
    $null = Test-ReadCall app_open @{target='settings';date='2031-01-01'} 2 INVALID_INPUT
    if ((Test-ReadCall app_open @{target='permissions'}).state -ne 'interactionRequired' -or
        (Test-ReadCall app_open @{target='calendar';date='2031-01-01'}).state -ne 'requested' -or
        (Test-ReadCall app_settings @{}).openWindows[0] -ne 'calendar') { throw 'Schedule a local window' }
    $fonts = Test-ReadCall app_fonts @{limit=2}
    if (!$fonts.items.Count) { throw 'No WPF fonts' }
    $null = Test-ReadCall app_configure @{ifVersion=$start.version;patch=@{fonts=@{latin='https://example.org/font'}}} 4 NOT_FOUND
    $patch = @{theme='light';layout=5;locked=$true;scalePercent=85;opacityPercent=80;visible=$false;
        taskSize='long';taskSort='priority';reverseSort=$true;period='week';sidebarWidth=271;
        sidebarHidden=$true;miniHidden=$true;mondayFirst=$true;scheduledReminders=$false;completedReminders=$true;
        fonts=@{latin=$fonts.items[0].key};position=@{left=34;top=56}}
    $data = @{ifVersion=$start.version;patch=$patch}
    $null = Submit-LocalPreview (Test-ReadCall app_configure $data) rejected desktop-reject 10
    if ((Test-ReadCall app_settings @{}).version -ne $start.version) { throw 'Rejected request changed settings' }
    $pending = Test-ReadCall app_configure $data
    $request = [guid]::NewGuid().ToString()
    $null = Test-ReadCall change_apply @{previewId=$pending.previewId;requestId=$request}
    $entry = (Test-ReadCall app_activity @{}).items | Where-Object requestId -eq $request
    if (!$entry.canCancel -or $entry.provider -ne 'desktop') { throw 'Missing pending app request' }
    $null = Test-ReadCall change_cancel @{requestId=[guid]::NewGuid().ToString()} 4 NOT_FOUND
    if ((Test-ReadCall change_cancel @{requestId=$request}).state -ne 'cancelled') { throw 'Withdrawal failed' }
    $stale = Test-ReadCall app_configure $data
    $saved = Submit-LocalPreview (Test-ReadCall app_configure $data) localSaved desktop-confirm 10
    $null = Test-ReadCall change_cancel @{requestId=$saved.requestId} 5 CONFLICT
    $null = Test-ReadCall change_apply @{previewId=$stale.previewId;requestId=[guid]::NewGuid().ToString()} 5 CONFLICT
    $null = Test-ReadCall app_configure $data 5 CONFLICT
    $now = Test-ReadCall app_settings @{}
    if ($now.theme -ne 'light' -or $now.layout -ne 5 -or $now.visible -or $now.fonts.latin -ne $fonts.items[0].key -or
        !$now.mondayFirst -or !$now.completedReminders -or $now.scheduledReminders -or !$now.locked -or
        $now.scalePercent -ne 85 -or $now.opacityPercent -ne 80 -or $now.taskSize -ne 'long' -or
        $now.taskSort -ne 'priority' -or !$now.reverseSort -or $now.period -ne 'week' -or !$now.miniHidden -or
        !$now.sidebarHidden -or $now.sidebarWidth -ne 271 -or $now.position.left -ne 34 -or $now.position.top -ne 56) {
        throw 'Missing desktop changes'
    }
    Set-FixtureScope desktop-auto 17
    $now = Test-ReadCall app_settings @{}
    if (!$now.automatic -or $now.visibleSources.Count -ne 1) { throw 'Unexpected source visibility' }
    $null = Test-ReadCall calendar_display @{ifVersion=$now.version;sourceIds=@('other');visible=$false} 3 FORBIDDEN
    $sourceId = $now.visibleSources[0]
    $null = Test-ReadCall source_preferences @{sourceId='other'} 3 FORBIDDEN
    $prefs = Test-ReadCall source_preferences @{sourceId=$sourceId}
    if (!$prefs.autoRefresh -or !$prefs.visible -or $prefs.isDefault -or $prefs.refreshScope -ne 'session') { throw 'Calendar options' }
    $option = @{sourceId=$sourceId;ifVersion=$prefs.version;patch=@{isDefault=$true;autoRefresh=$false}}
    $null = Submit-LocalPreview (Test-ReadCall source_configure $option) localSaved desktop-confirm 17
    $null = Test-ReadCall source_configure $option 5 CONFLICT
    $savedOptions = Test-ReadCall source_preferences @{sourceId=$sourceId}
    if ($savedOptions.autoRefresh -or !$savedOptions.isDefault) { throw 'Default target not changed' }
    $hide = Test-ReadCall calendar_display @{ifVersion=$now.version;sourceIds=@($now.visibleSources);visible=$false}
    $null = Submit-LocalPreview $hide localSaved desktop-drain 17
    $null = Submit-LocalPreview (Test-ReadCall app_command @{action='shortcuts'}) localSaved desktop-drain 17
    $null = Submit-LocalPreview (Test-ReadCall app_command @{action='syncAll'}) requested desktop-confirm 17
    $null = Submit-LocalPreview (Test-ReadCall app_command @{action='quit'}) rejected desktop-reject 17
    $final = Test-ReadCall app_settings @{}
    if ($final.visibleSources.Count -or $final.shortcuts.Count -ne 3) { throw 'Local action not reflected' }
    $null = Submit-LocalPreview (Test-ReadCall app_configure @{ifVersion=$final.version;patch=@{startOnLogin=$true}}) rejected desktop-reject 17
    $revoked = Test-ReadCall app_command @{action='resetLayout'}
    Set-FixtureScope desktop-restore 17
    $null = Test-ReadCall change_apply @{previewId=$revoked.previewId;requestId=[guid]::NewGuid().ToString()} 5 PREVIEW_EXPIRED
    $null = Test-ReadCall app_open @{target='notes';sourceId='private';id='no'} 3 FORBIDDEN
    $null = Test-ReadCall app_open @{target='calendar';sourceId=$now.visibleSources[0];period='day'} 2 INVALID_INPUT
    $null = Test-ReadCall app_open @{target='reminders';smartList='today'} 3 FORBIDDEN
    $null = Test-ReadCall task_order @{} 3 FORBIDDEN
    $link = @{target='notes';sourceId='00000000000000000000000000000047';id='note_sample';noteLink=@{line=1;offset=3;ifVersion='rev1'}}
    $null = Test-ReadCall app_open $link 3 FORBIDDEN
    Set-FixtureScope desktop-note-link 18
    if ((Test-ReadCall app_open $link).state -ne 'interactionRequired') { throw 'Links require a local gesture' }
    $null = Test-ReadCall app_open ($link + @{find='different'}) 2 INVALID_INPUT
    $null = Test-ReadCall app_open @{target='notes';sourceId=$link.sourceId;noteLink=$link.noteLink} 2 INVALID_INPUT
    Set-FixtureScope desktop-order 18
    $null = Test-ReadCall app_open $link 3 FORBIDDEN
    $order = Test-ReadCall task_order @{}
    if ($order.ids.Count -ne 2 -or $order.sort -ne 'priority' -or !$order.reverse) { throw 'Task order scope' }
    $ordered = (Test-ReadCall task_list @{sort='manual'}).items
    $source = $ordered[0].sourceId
    if ($ordered.Count -ne 2 -or $ordered[0].title -ne 'Zulu' -or (Test-ReadCall task_list @{sort='title'}).items[0].title -ne 'Echo' -or
        $order.ids[0] -ne $ordered[0].id -or $order.ids[1] -ne $ordered[1].id) { throw 'Task order and list differ' }
    $null = Test-ReadCall app_open @{target='reminders';sourceId=$source;id=$ordered[0].id;showCompleted=$true}
    $null = Test-ReadCall app_open @{target='widget';smartList='today';query='Zu'}
    $null = Test-ReadCall app_open @{target='reminders';smartList='flagged';groupToday=$true} 2 INVALID_INPUT
    $null = Test-ReadCall app_open @{target='reminders';tags=@('private')} 3 FORBIDDEN
    $null = Test-ReadCall task_order @{sourceId='private'} 3 FORBIDDEN
    $null = Test-ReadCall task_order @{offset=1} 2 INVALID_INPUT
    if ((Test-ReadCall task_order @{offset=1;ifVersion=$order.version}).ids[0] -ne $ordered[1].id) { throw 'Order page' }
    $null = Test-ReadCall task_reorder @{ids=@('private',$order.ids[0]);ifVersion=$order.version} 4 NOT_FOUND
    $swap = @{ids=@($order.ids[1],$order.ids[0]);ifVersion=$order.version}
    $null = Submit-LocalPreview (Test-ReadCall task_reorder $swap) localSaved desktop-drain 18
    Set-FixtureScope desktop-verify 18
    $null = Test-ReadCall task_reorder $swap 5 CONFLICT
    if ((Test-ReadCall task_list @{sort='manual'}).items[0].title -ne 'Echo') { throw 'Order not applied' }
    $null = Test-ReadCall recovery_list @{sourceId=$source} 3 FORBIDDEN
    Set-FixtureScope desktop-recovery 26
    $null = Test-ReadCall recovery_list @{sourceId='other'} 3 FORBIDDEN
    $drafts = Test-ReadCall recovery_list @{sourceId=$source}
    if ($drafts.items.Count -ne 1 -or !$drafts.items[0].canDiscard) { throw 'Draft permission' }
    $draft = @{sourceId=$source;id=$drafts.items[0].id;ifVersion=$drafts.items[0].version}
    if ((Test-ReadCall recovery_open $draft).state -ne 'interactionRequired') { throw 'Local draft inspection' }
    $oldCopy = Test-ReadCall recovery_discard $draft
    Set-FixtureScope desktop-updated 26
    $null = Test-ReadCall change_apply @{previewId=$oldCopy.previewId;requestId=[guid]::NewGuid().ToString()} 5 CONFLICT
    $null = Test-ReadCall recovery_list @{sourceId=$source;offset=1;ifVersion=$drafts.version} 5 CONFLICT
    $null = Test-ReadCall recovery_open $draft 5 CONFLICT
    $draft.ifVersion = (Test-ReadCall recovery_list @{sourceId=$source}).items[0].version
    $null = Submit-LocalPreview (Test-ReadCall recovery_discard $draft) localSaved desktop-confirm 26
    Set-FixtureScope desktop-check-discard 26
    if ((Test-ReadCall recovery_list @{sourceId=$source}).items.Count) { throw 'Discarded draft is still present' }
    Set-FixtureScope desktop-off 1
    $null = Test-ReadCall app_settings @{} 3 FORBIDDEN
    'Passed isolated local settings, fonts, window requests, display filters, consent, receipts and revocation'
}

function Test-SubscriptionScope {
    Set-FixtureScope desktop-sub-read 5
    $null = Test-ReadCall app_settings @{} 3 FORBIDDEN
    $null = Test-ReadCall subscription_add @{code='cn_zh'} 3 FORBIDDEN
    if ((Test-ReadCall subscription_catalog @{}).items.code -notcontains 'cn_zh') { throw 'Missing holiday catalog' }
    $null = Test-ReadCall subscription_events @{includeNotes=$true} 3 FORBIDDEN
    $null = Test-ReadCall subscription_events @{includeLocation=$true} 3 FORBIDDEN
    $null = Test-ReadCall subscription_events @{includeAttachments=$true} 3 FORBIDDEN
    Set-FixtureScope desktop-subscriptions 12
    $null = Test-ReadCall subscription_add @{name='Private';url='https://localhost/test.ics'} 2 INVALID_INPUT
    $custom = @{name='Test feed';url='webcal://fixture.example/a.ics?key=opaque'}
    $preview = Test-ReadCall subscription_add $custom
    if ((ConvertTo-WcalJson $preview) -match 'opaque|a\.ics') { throw 'Subscription address in preview' }
    $created = Submit-LocalPreview $preview localSaved desktop-confirm 12
    $null = Test-ReadCall subscription_add $custom 5 CONFLICT
    $recent = Test-ReadCall subscription_list @{}
    if ((ConvertTo-WcalJson $recent) -match 'opaque|a\.ics' -or $recent.items[0].id -ne $created.id -or
        $recent.items[0].version -ne $created.version -or $recent.items[0].state -ne 'ready') { throw 'Incorrect new subscription' }
    $null = Test-ReadCall subscription_update @{id=$created.id;ifVersion=$created.version;patch=@{showSolarTerms=$false}} 2 INVALID_INPUT
    $first = Test-ReadCall subscription_events @{id=$created.id;limit=1;includeNotes=$true;includeLocation=$true;includeAttachments=$true;includeUrl=$true}
    $cal = $first.items[0]
    if ($cal.title -ne 'Gallery' -or $cal.url -ne 'https://example.org/info' -or $cal.location -notlike 'Annex*' -or
        $first.nextOffset -ne 1 -or $cal.notes.Length -ne 4096 -or $cal.nextNotesOffset -ne 4096 -or
        $cal.attachments.Count -ne 2 -or (ConvertTo-WcalJson $first) -match 'external') { throw 'Subscription details or file metadata' }
    $more = Test-ReadCall subscription_events @{id=$created.id;eventId=$cal.id;includeNotes=$true;notesOffset=$cal.nextNotesOffset;ifVersion=$first.version}
    if ($more.items[0].notes.Length -ne 204) { throw 'Description continuation' }
    $next = Test-ReadCall subscription_events @{id=$created.id;offset=$first.nextOffset;ifVersion=$first.version}
    if ($next.items.Count -ne 1 -or $next.items[0].id -eq $cal.id) { throw 'Subscription paging' }
    $read = @{sourceId=$created.id;kind='subscription';id=$cal.id;ifVersion=$cal.version;fileId=($cal.attachments | Where-Object downloadable).id}
    if ((Test-ReadCall file_download $read).base64 -cne 'SGk=') { throw 'Inline subscription file' }
    $other = $read.Clone()
    $other.fileId = ($cal.attachments | Where-Object { !$_.downloadable }).id
    $null = Test-ReadCall file_download $other 3 READ_ONLY
    $change = @{id=$created.id;ifVersion=$created.version;patch=@{refreshHours=12;color='#aabbcc';visible=$false}}
    $edited = Submit-LocalPreview (Test-ReadCall subscription_update $change) localSaved desktop-drain 12
    $null = Test-ReadCall subscription_update $change 5 CONFLICT
    $details = (Test-ReadCall subscription_list @{id=$created.id}).items[0]
    if ($details.color -cne '#AABBCC' -or $details.visible -or !$details.enabled -or $details.refreshHours -ne 12) { throw 'Display settings' }
    $route = @{id=$created.id;ifVersion=$edited.version;patch=@{useSystemProxy=$true;resolveAtProxy=$true}}
    $null = Submit-LocalPreview (Test-ReadCall subscription_update $route) rejected desktop-reject 12
    $cn = Submit-LocalPreview (Test-ReadCall subscription_add @{code='cn_zh'}) localSaved desktop-confirm 12
    $settings = @{id=$cn.id;ifVersion=$cn.version;patch=@{showSolarTerms=$false;dayOffColor='#FF8888';workdayColor='#333333'}}
    $null = Submit-LocalPreview (Test-ReadCall subscription_update $settings) localSaved desktop-drain 12
    $days = (Test-ReadCall subscription_events @{id=$cn.id}).items
    if ($days.holiday -contains 'solarterm' -or $days.dayMarkColor -notcontains '#FF8888' -or
        $days.dayMarkColor -notcontains '#333333') { throw 'Holiday override' }
    $line = (ConvertTo-WcalJson @{id=$cn.id}) | & $wcal subscription refresh @mode --json --input -
    if ($LASTEXITCODE -or !(Test-Json -Json $line -Schema $schema) -or
        ($line | ConvertFrom-Json).data.state -ne 'requested') { throw 'Subscription refresh' }
    $null = Test-ReadCall subscription_refresh @{id=$cn.id} 6 BUSY
    $catalog = Test-ReadCall subscription_list @{limit=1}
    $null = Test-ReadCall subscription_list @{offset=1;ifVersion='old'} 5 CONFLICT
    $null = Submit-LocalPreview (Test-ReadCall subscription_enable_all @{ifVersion=$catalog.version;enabled=$false}) localSaved desktop-drain 12
    $null = Test-ReadCall file_download $read 4 NOT_FOUND
    $null = Test-ReadCall subscription_events @{id=$cn.id} 4 TARGET_REQUIRED
    $list = Test-ReadCall subscription_list @{}
    if ($list.items.enabled -contains $true) { throw 'Bulk disable' }
    $null = Submit-LocalPreview (Test-ReadCall subscription_enable_all @{ifVersion=$list.version;enabled=$true}) localSaved desktop-drain 12
    $item = (Test-ReadCall subscription_list @{id=$created.id}).items[0]
    $null = Submit-LocalPreview (Test-ReadCall subscription_remove @{id=$created.id;ifVersion=$item.version}) localSaved desktop-confirm 12
    $null = Test-ReadCall file_download $read 4 NOT_FOUND
    Set-FixtureScope desktop-sub-read 5
    $null = Test-ReadCall file_download $read 3 FORBIDDEN
    $null = Test-ReadCall subscription_remove @{id=$cn.id;ifVersion=$cn.version} 3 FORBIDDEN
    if ((Test-ReadCall subscription_list @{}).items.Count -ne 1) { throw 'Removal did not persist' }
    Set-FixtureScope desktop-off 1
    'Passed permission-scoped holiday and ICS subscriptions, projection, attachments, edits, refresh and removal'
}
