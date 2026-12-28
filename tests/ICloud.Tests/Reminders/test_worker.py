"""Run explicitly in the pinned Python environment. No network, Apple account or user data."""
import base64
import gzip
from datetime import datetime, timezone
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "src/ICloud/Reminders"))
from pyicloud.common.cloudkit import CKRecord, CKTombstoneRecord
from pyicloud.services.reminders import RemindersService
from pyicloud.services.reminders._protocol import _encode_crdt_document, _encode_urgent_presentation_alarms
import wc_read as read
import wc_session as session
import wc_write as write
import wc_notes as notes
import wc_note_document as nd
import wc_note_objects as objects
import wc_structured_notes as structured
from pyicloud.services.notes.encoding import encode_new_note, replace_inline_note_text, validate_rich_document
from pyicloud.services.notes.models.rich import NoteParagraph, NoteTextRun, RichNoteBody
from pyicloud.services.notes.service import NotesService


def record(name, **fields):
    return CKRecord(recordName=name, recordType=name.split("/")[0], recordChangeTag="1", fields=fields)


def value(text):
    return write.field("STRING", text)


class TestBridge(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch("requests.sessions.Session.send", side_effect=AssertionError("Network")))
        self.service = RemindersService("https://fixture.icloud.com.cn", None, {})
        self.list = "List/" + str(uuid4()).upper()
        self.other = "List/" + str(uuid4()).upper()
        self.name = "Reminder/" + str(uuid4()).upper()
        self.records = {
            self.list: record(self.list, Name=value("A")),
            self.other: record(self.other, Name=value("B")),
            self.name: record(self.name, List=write.reference(self.list), Flagged=write.field("INT64", 1),
                              TitleDocument=value(_encode_crdt_document("Example")))}

    def snapshot(self, account="unit"):
        with patch.object(read, "private_records", return_value=self.records):
            return read.CloudSnapshot(self.service, account, {})

    def change(self, data, **overrides):
        s = self.snapshot()
        key = s.key(self.name)
        request = dict(action="edit", id=key, sourceId=s.key(self.list),
                       version=s.rows[key]["version"], patch=data)
        return write.Change(s, {**request, **overrides})

    def test_regions_and_purpose(self):
        state = dict(user="example", identity="7", data=dict(session_token="fake", client_id="unit"),
                     cookies="#LWP-Cookies-2.0\n")
        sealed = base64.b64encode(session.dpapi("CN", json.dumps(state).encode()))
        self.assertEqual(state, session.restore("CN", sealed))
        with self.assertRaises(session.Failure):
            session.restore("US", sealed)
        with self.assertRaises(session.Failure):
            session.restore("CN", sealed, probe=True)
        with self.assertRaises(session.Failure):
            session.restore("CN", b"broken")

    def test_boundary(self):
        root = "https://fixture.icloud.com.cn"
        for path in ("records/modify", "assets/upload"):
            self.assertFalse(session.allowed("POST", root + session.DB + path, "CN", root=root))
            self.assertTrue(session.allowed("POST", root + session.DB + path, "CN", root=root, write=True))
        self.assertFalse(session.allowed("POST", root + session.DB.replace("private", "shared") + "records/query",
                                         "CN", root=root))
        self.assertFalse(session.allowed("POST", "https://setup.icloud.com/setup/ws/1/validate", "CN"))
        for url in ("https://icloud-content.com.cn.test.invalid/x", "http://a.icloud-content.com/x",
                    "https://user@a.icloud-content.com/x"):
            with self.assertRaises(session.Failure):
                session.asset_url(url)

    def test_distinct_accounts(self):
        a, b = self.snapshot(), self.snapshot("another")
        self.assertFalse(set(a.rows) & set(b.rows))
        self.assertNotIn(self.name, json.dumps(a.data()))
        self.assertTrue(a.data()["tasks"][0]["flagged"])
        self.assertFalse(a.data()["tasks"][0]["urgent"])

    def test_urgent_decodes_actual_state(self):
        for enabled in (False, True):
            data = _encode_urgent_presentation_alarms(enabled=enabled, person_id="test")
            asset = SimpleNamespace(size=len(data), downloadedData=data)
            self.assertEqual([enabled, "test"], read.load_urgent(asset))
        self.assertIsNone(read.load_urgent(SimpleNamespace(size=1, downloadedData=b"{")))
        self.assertIsNone(read.load_urgent(None))
        with self.assertRaises(session.Failure):
            self.change(dict(urgent=True, dueDate="2031-02-04", time="12:00"))

    def test_pagination_and_deleted_rows(self):
        pages = [SimpleNamespace(moreComing=True, syncToken="a", records=list(self.records.values())),
                 SimpleNamespace(moreComing=False, syncToken="b", records=[
                     CKTombstoneRecord(recordName=self.name, recordType="Reminder", deleted=True)])]
        with patch.object(self.service._reads, "_iter_zone_change_pages", return_value=pages):
            self.assertNotIn(self.name, read.private_records(self.service))
        with patch.object(self.service._reads, "_iter_zone_change_pages", return_value=[pages[0], pages[0]]):
            with self.assertRaises(session.Failure):
                read.private_records(self.service)

    def test_simple_repeat(self):
        for invalid in (0, True, 5, "1"):
            with self.assertRaises(session.Failure):
                self.change(dict(repeat=invalid, dueDate="2031-02-04", time=None))
        with self.assertRaises(session.Failure):
            self.change(dict(repeat=1))
        primary, child = self.change(dict(repeat="FREQ=WEEKLY", dueDate="2031-02-04", time=None)).operations()
        self.assertEqual(1, child.record.fields.get_value("Frequency"))
        self.assertEqual(self.name, child.record.parent.recordName)
        self.records[child.record.recordName] = child.record.model_copy(update={"recordChangeTag": "1"})
        self.records[self.name] = record(self.name, List=write.reference(self.list), **dict(primary.record.fields))
        snap = self.snapshot()
        self.assertEqual("FREQ=WEEKLY", snap.rows[snap.key(self.name)]["repeat"])
        self.assertEqual(3, self.change(dict(repeat="FREQ=YEARLY")).operations()[1].record.fields.get_value("Frequency"))
        self.assertEqual([], self.change(dict(repeat=None)).operations()[0].record.fields.get_value("RecurrenceRuleIDs"))
        with self.assertRaises(session.Failure):
            self.change(dict(completed=True))
        with self.assertRaises(session.Failure):
            self.change({}, action="delete")

    def test_custom_recurrence_selectors_and_count(self):
        for rule in ("FREQ=DAILY;INTERVAL=10;COUNT=17", "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR",
                     "FREQ=MONTHLY;BYDAY=2TU", "FREQ=MONTHLY;BYMONTHDAY=1,15,-1",
                     "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1",
                     "FREQ=YEARLY;BYMONTH=2,7;COUNT=5", "FREQ=YEARLY;BYDAY=TU;BYWEEKNO=12,-1",
                     "FREQ=YEARLY;BYYEARDAY=100,-15"):
            _, child = self.change(dict(repeat=rule, dueDate="2031-02-04", time=None)).operations()
            actual = child.record.model_copy(update={"recordChangeTag": "2"})
            self.assertEqual(rule, write.wc_rules.describe(actual))
        for invalid in ("FREQ=WEEKLY;BYDAY=0MO", "FREQ=MONTHLY;BYMONTHDAY=-34", "FREQ=YEARLY;COUNT=0",
                        "FREQ=DAILY;BYWEEKNO=2", "FREQ=DAILY;INTERVAL=1;INTERVAL=2", "FREQ=HOURLY"):
            with self.assertRaises(session.Failure):
                self.change(dict(repeat=invalid, dueDate="2031-02-04", time=None))

    def test_unknown_rule_keeps_independent_text_edit(self):
        rule = str(uuid4()).upper()
        self.records[self.name] = record(self.name, List=write.reference(self.list),
            RecurrenceRuleIDs=write.field("STRING_LIST", [rule]))
        self.records["RecurrenceRule/" + rule] = record("RecurrenceRule/" + rule, Reminder=write.reference(self.name),
            Frequency=write.field("INT64", 0), FutureField=value("custom"))
        result = self.change({"notes": "Changed"}).operations()
        self.assertEqual(1, len(result))
        self.assertNotIn("RecurrenceRuleIDs", result[0].record.fields)
        for patch_fields in (dict(repeat=None), dict(dueDate="2031-02-04", time=None), dict(completed=True)):
            with self.assertRaises(session.Failure):
                self.change(patch_fields)

    def test_completion_time(self):
        stamp = datetime(2031, 3, 12, 20, 45, tzinfo=timezone.utc)
        for done in (True, False):
            self.records[self.name] = record(self.name, List=write.reference(self.list),
                Completed=write.field("INT64", int(done)),
                CompletionDate=write.field("TIMESTAMP", int(stamp.timestamp() * 1000)))
            item = self.snapshot().data()["tasks"][0]
            self.assertEqual(done, item["completed"])
            if done:
                self.assertEqual(stamp, datetime.fromisoformat(item["completedAt"]))
            else:
                self.assertIsNone(item["completedAt"])

    def test_only_changed_fields(self):
        op = self.change({"flagged": False}).operations()[0]
        self.assertEqual({"LastModifiedDate", "ResolutionTokenMap", "Flagged"}, set(op.record.fields))
        self.assertEqual("1", op.record.recordChangeTag)
        self.assertEqual("update", op.operationType)
        self.assertEqual(0, op.record.fields.get_value("Flagged"))

    def test_list_management(self):
        s = self.snapshot()
        key, version = s.key(self.list), s.list_version(self.records[self.list])
        def change(action, **values):
            request = dict(action=action, sourceId=key, version=version, requestId=str(uuid4()))
            return write.ListChange(s, {**request, **values})
        added = change("createList", sourceId=s.account, version=None, patch=dict(name="Another"))
        self.assertEqual("List", added.ops[0].record.recordType)
        self.assertEqual("Another", added.ops[0].record.fields.get_value("Name"))
        self.assertFalse(added.matches(s))
        section = change("createSection", patch=dict(name="New"))
        self.assertEqual(["ListSection"], [o.record.recordType for o in section.ops])
        self.assertEqual(self.list, section.ops[0].record.parent.recordName)
        renamed = change("renameList", patch=dict(name="Renamed"))
        self.assertEqual({"Name", "ResolutionTokenMap"}, set(renamed.ops[0].record.fields))
        removed = change("deleteList")
        self.assertEqual({self.list, self.name}, removed.removed)
        self.assertTrue(all(o.record.recordChangeTag == "1" and o.record.fields.get_value("Deleted") == 1
                            for o in removed.ops))
        self.assertFalse(removed.matches(s))
        for args in [dict(version="old"), dict(sourceId=s.key(self.other)), dict(patch=dict(name="x"))]:
            with self.assertRaises(session.Failure):
                change("deleteList", **args)
        self.records[self.name].recordChangeTag = "2"
        with self.assertRaises(session.Failure):
            change("deleteList")
        with self.assertRaises(session.Failure):
            change("createList", sourceId="different", version=None, patch=dict(name="Another"))

    def test_target_and_conflict(self):
        for values in (dict(version="old"), dict(sourceId=self.snapshot().key(self.other)),
                       dict(id=self.snapshot("another").key(self.name))):
            with self.assertRaises(session.Failure):
                self.change({"title": "new"}, **values)
        moved = self.change({"destination": self.snapshot().key(self.other)}).operations()[0]
        self.assertEqual(self.other, moved.record.parent.recordName)
        self.assertEqual(self.other, moved.record.fields.get_value("List").recordName)
        self.assertEqual(1, self.change(None, action="delete").operations()[0].record.fields.get_value("Deleted"))

    def test_create_and_schedule(self):
        change = self.change(dict(title="Example", dueDate="2031-04-28", time="08:30", priority=5),
                             action="create", id=None, requestId=str(uuid4()))
        records = [op.record for op in change.operations()]
        self.assertEqual(["Reminder", "Alarm", "AlarmTrigger"], [r.recordType for r in records])
        self.assertEqual(self.list, records[0].parent.recordName)
        self.assertEqual(records[0].recordName, records[1].parent.recordName)
        token = json.loads(records[0].fields.get_value("ResolutionTokenMap"))["map"]["dueDate"]
        self.assertEqual(100_000_000_000 + token["modificationTime"],
                         records[1].fields.get_value("DueDateResolutionTokenAsNonce"))
        components = json.loads(records[2].fields.get_value("DateComponentsData"))
        self.assertEqual((2031, 4, 28, 8, 30), tuple(components[k] for k in ("year", "month", "day", "hour", "minute")))
        self.assertEqual("2031-04-28T00:00:00+00:00", write.schedule("2031-04-28", None)[0].isoformat())

    def test_related_records(self):
        created = self.change(dict(tags=["example", "旅行"], url="https://example.org/",
                                   location=dict(name="Museum", lat=40.0, lon=90.0, radius=100, leaving=False)))
        ops = created.operations()
        self.assertCountEqual(["Reminder", "Hashtag", "Hashtag", "Attachment", "Alarm", "AlarmTrigger"],
                              [op.record.recordType for op in ops])
        self.assertEqual("Location", ops[-1].record.fields.get_value("Type"))
        self.assertNotIn("TitleDocument", ops[0].record.fields)

    def test_reject_unsupported_patch(self):
        for data in ({"dueDate": None}, {"urgent": True}, {"flagged": 1}, {"priority": 8},
                     {"url": "file:///data"}, {"title": "\n"}, {"tags": ["bad tag"]},
                     {"time": "25:00", "dueDate": "2031-11-02"}, {"location": {}}, {"account": "x"}):
            with self.assertRaises(session.Failure):
                self.change(data)

    def test_image_filename_and_asset(self):
        img = dict(data=base64.b64encode(b"\xff\xd8\xff\xd9").decode(), width=1, height=1)
        change = self.change(dict(image=img))
        with patch.object(change, "upload", return_value=write.field("ASSETID", {"size": 4})):
            change.prepare_assets()
        attachment = change.operations()[1].record
        self.assertEqual("Image", attachment.fields.get_value("Type"))
        self.assertTrue(attachment.model_dump(mode="json")["fields"]["FileName"]["isEncrypted"])

    def test_never_retry_after_modify(self):
        http = object.__new__(session.MemorySession)
        http.region = "CN"
        http.root = "https://fixture.icloud.com.cn"
        http.write = True
        request = SimpleNamespace(method="POST", url=http.root + session.DB + "records/modify")
        with self.assertRaises(AssertionError):
            http.send(request)
        with self.assertRaisesRegex(session.Failure, "replay"):
            http.send(request)

    def test_section_membership_roundtrip(self):
        import wc_sections as sections
        member, group = str(uuid4()).upper(), str(uuid4()).upper()
        source = dict(memberships=[dict(memberID=member, groupID=group, modifiedOn=1.0, extra=7)],
                      minimumSupportedVersion=sections.VERSION, future=123)
        new_member = str(uuid4()).upper()
        changed = json.loads(sections.encode_change(source, new_member, group))
        self.assertEqual(source["memberships"][0], changed["memberships"][0])
        self.assertEqual(123, changed["future"])
        self.assertEqual(1, len(source["memberships"]))
        cleared = json.loads(sections.encode_change(changed, new_member, None))
        self.assertNotIn("groupID", cleared["memberships"][1])
        self.assertGreater(cleared["memberships"][1]["modifiedOn"], changed["memberships"][1]["modifiedOn"])

    def test_phone_sections_and_offline_asset(self):
        import wc_sections as sections
        group = str(uuid4()).upper()
        document = dict(minimumSupportedVersion=sections.VERSION, memberships=[
            dict(memberID=self.name.split("/")[1], groupID=group, modifiedOn=1.0)])
        key = "ListSection/" + group
        self.records[key] = record(key, List=write.reference(self.list), DisplayName=value("Sample"))
        self.records[self.list] = record(self.list, Name=value("A"), MembershipsOfRemindersInSectionsChecksum=value("v1"))
        s = self.snapshot()
        self.assertFalse(s.rows[s.key(self.name)]["canSection"])
        with self.assertRaisesRegex(session.Failure, "sections"):
            self.change(dict(section=dict(name="New")))
        with self.assertRaisesRegex(session.Failure, "sections"):
            self.change(dict(destination=s.key(self.other)))
        with patch.object(sections, "asset_bytes", return_value=json.dumps(document).encode()):
            s = self.snapshot()
            self.assertEqual(s.key(key), s.rows[s.key(self.name)]["sectionId"])
            self.assertNotIn(group, json.dumps(s.data()))
            self.assertTrue(s.rows[s.key(self.name)]["canSection"])
            self.assertEqual("Sample", s.data()["lists"][0]["sections"][0]["name"])
            remove = self.change(dict(section=None))
            self.assertNotIn("groupID", json.loads(remove.section_data)["memberships"][0])
            with self.assertRaisesRegex(session.Failure, "conflict"):
                self.change(dict(section=dict(name="sample")))
        with patch.object(sections, "asset_bytes", return_value=b'{"minimumSupportedVersion":99999999,"memberships":[]}'):
            self.assertIsNone(sections.read_document(self.records[self.list]))

    def test_create_section_atomic_and_versioned(self):
        import wc_sections as sections
        change = self.change(dict(section=dict(name="Work")))
        with patch.object(change, "upload", return_value=write.field("ASSETID", {"size": len(change.section_data)})):
            change.prepare_assets()
        ops = change.operations()
        self.assertEqual(["List", "ListSection"], [op.record.recordType for op in ops])
        self.assertEqual("1", ops[0].record.recordChangeTag)
        self.assertEqual(self.list, ops[1].record.parent.recordName)
        self.assertEqual(self.list, ops[1].record.fields.get_value("List").recordName)
        self.assertEqual("Work", ops[1].record.fields.get_value("DisplayName"))
        self.assertTrue(ops[1].record.model_dump(mode="json")["fields"]["DisplayName"]["isEncrypted"])
        self.assertIn(sections.CHECKSUM, ops[0].record.fields)
        group = json.loads(change.section_data)["memberships"][0]["groupID"]
        self.assertEqual("ListSection/" + group, ops[1].record.recordName)
        with self.assertRaisesRegex(session.Failure, "conflict"):
            self.change(dict(section=dict(id="missing", version="old")))
        for title in ("", "a"*65, "Name\nX"):
            with self.assertRaisesRegex(session.Failure, "input"):
                self.change(dict(section=dict(name=title)))

    def test_ordered_move_changes_parents_before_child(self):
        raw = self.name.split("/")[1]
        self.records[self.list] = record(self.list, Name=value("A"), ReminderIDs=value(json.dumps([raw])))
        self.records[self.other] = record(self.other, Name=value("B"), ReminderIDs=value("[]"))
        move = self.change(dict(destination=self.snapshot().key(self.other)))
        ops = move.operations()
        self.assertEqual([self.list, self.other, self.name], [op.record.recordName for op in ops])
        self.assertEqual([], json.loads(ops[0].record.fields.get_value("ReminderIDs")))
        self.assertEqual([raw], json.loads(ops[1].record.fields.get_value("ReminderIDs")))
        self.assertEqual(self.other, ops[2].record.parent.recordName)

    def test_legacy_clock(self):
        timed = read.legacy_date([20310312, 2031, 3, 12, 9, 30, 570])
        self.assertTrue(timed.startswith("2031-03-12T09:30:00"))
        self.assertEqual("2031-03-12", read.legacy_date([20310312, 2031, 3, 12, 8, 0, 480], True))
        self.assertIsNone(read.legacy_date([20310312, 2031, 3, 12, 25, 30, 1530]))

    def test_legacy(self):
        data = dict(Collections=[dict(guid="a", title="One"), dict(guid="b", title="Two", deleted=True)],
                    Reminders=[dict(guid="1", pGuid="a", title="Example",
                                    dueDate=[20310312, 2031, 3, 12, 9, 30, 0], dueDateIsAllDay=False,
                                    completedDate=[20310311, 2031, 3, 11, 18, 45, 1125]),
                               dict(guid="2", pGuid="b", title="Hidden")])
        result = read.legacy_data(data, "example")
        self.assertEqual(1, len(result["tasks"]))
        self.assertFalse(result["tasks"][0]["editable"])
        self.assertEqual("2031-03-12", result["tasks"][0]["dueDate"])
        self.assertTrue(result["tasks"][0]["completedAt"].startswith("2031-03-11T18:45:00"))
        data["Reminders"][0]["completedDate"] = [20310311, 2031, 3, 11]
        item = read.legacy_data(data, "example")["tasks"][0]
        self.assertEqual("2031-03-11", item["completedDate"])
        self.assertIsNone(item["completedAt"])


class TestNotes(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch("requests.sessions.Session.send", side_effect=AssertionError("Network")))
        self.enterContext(patch("requests.adapters.HTTPAdapter.send", side_effect=AssertionError("Adapter")))
        self.root = "https://fixture.icloud.com.cn"
        self.session = SimpleNamespace(sent=False, root=self.root, region="CN")
        self.service = NotesService(self.root, None, {})
        self.api = SimpleNamespace(session=self.session, notes=self.service)
        self.maps = notes.Handles("CN", "unit")
        self.id = self.maps.add("note", "private-record")
        self.folder = self.maps.add("folder", "private-folder")
        self.destination = self.maps.add("folder", "new-folder")

    @staticmethod
    def item(tag="start", title="First", body="Test", folder="private-folder"):
        return SimpleNamespace(id="private-record", folder_id=folder, title=title, is_locked=False,
                               snippet="Example", modified_at=None, is_deleted=folder == notes.TRASH,
                               record_change_tag=tag, text=title + "\n\n" + body + "\n")

    def mock_note(self, original, confirmed=None, unsupported=False):
        def plain(key, tag, *, existing_image=None):
            current = confirmed if confirmed and confirmed.record_change_tag == tag else original
            data = b"not-plain" if unsupported else base64.b64decode(
                encode_new_note(current.title, notes.body_text(current)).body)
            record = SimpleNamespace(fields=SimpleNamespace(get_value=lambda name: data))
            return record, current.folder_id

        self.enterContext(patch.object(self.service, "_require_write_note", side_effect=plain))
        self.enterContext(patch.object(self.service, "get", side_effect=[original, confirmed] if confirmed else [original]))

    def request(self, action, **kw):
        if action not in ("create", "browse"):
            kw["id"] = self.id
        if action in notes.WRITES and action != "create":
            kw.setdefault("version", read.opaque("revision", "unit", "private-record", "start"))
        return notes.dispatch(self.api, "CN", "unit", dict(action=action, handle=self.maps.seal(), **kw))

    def test_access(self):
        for endpoint in ("changes/zone", "records/lookup", "records/query"):
            url = self.root + session.NOTES_DB + endpoint
            self.assertTrue(session.allowed("POST", url, "CN", root=self.root, notes=True))
            self.assertFalse(session.allowed("POST", url, "CN", root=self.root, write=True))
        for endpoint in ("assets/upload", "assets/rereference", "records/modify"):
            url = self.root + session.NOTES_DB + endpoint
            self.assertFalse(session.allowed("POST", url, "CN", root=self.root, notes=True))
        for path in (session.DB + "records/modify", session.NOTES_DB.replace("private", "shared") + "records/modify",
                     session.NOTES_DB + "assets/upload"):
            self.assertFalse(session.allowed("POST", self.root + path, "CN", root=self.root, notes=True, write=True))
        token = self.maps.seal()
        self.assertEqual("private-record", notes.Handles("CN", "unit", token).find("note", self.id))
        self.assertNotIn("private-record", token)
        for region, owner in (("US", "unit"), ("CN", "different")):
            with self.assertRaises(session.Failure):
                notes.Handles(region, owner, token)
        with self.assertRaises(session.Failure):
            self.maps.find("folder", self.id)

    def test_catalog_limits(self):
        note = record("Note/unit", TitleEncrypted=write.field("STRING", "Public title", True), SnippetEncrypted=write.field("STRING", "Summary", True))
        locked = record("PasswordProtectedNote/unit", TitleEncrypted=write.field("STRING", "Sensitive", True), SnippetEncrypted=write.field("STRING", "Hidden", True))
        folder = record("Folder/unit")
        folder.recordName = notes.DEFAULT
        page = SimpleNamespace(moreComing=False, records=[note, locked, folder])
        with patch.object(self.service, "folders", return_value=[]), \
                patch.object(self.service.raw, "changes", return_value=[page]) as changes:
            result = self.request("browse")
            self.assertNotIn("TextDataEncrypted", changes.call_args.kwargs["zone_req"].desiredKeys)
            self.assertTrue(result["folders"][0]["isDefault"])
            self.assertTrue(result["folders"][0]["isPrivate"])
            self.assertTrue(result["rows"][0]["isPrivate"])
            self.assertEqual(read.opaque("revision", "unit", note.recordName, "1"), result["rows"][0]["revision"])
            self.assertIsNone(result["rows"][1]["revision"])
            raw = json.dumps(result)
            self.assertNotIn("Note/unit", raw)
            self.assertIn("Public title", raw)
            self.assertNotIn("Sensitive", raw)
            self.assertNotIn("Hidden", raw)
            self.assertNotIn("body", raw)
            locked_id = next(r["id"] for r in result["rows"] if r["locked"])
            with self.assertRaises(session.Failure):
                notes.Handles("CN", "unit", result["handle"]).find("note", locked_id)
            page.moreComing, page.syncToken = True, "repeated"
            changes.return_value = [page, page]
            with self.assertRaisesRegex(session.Failure, "pagination"):
                self.request("browse")

    def test_catalog_reads_pin_index_without_loading_bodies(self):
        a, b, c = (record("Note/" + label) for label in "abc")
        def pin(note, flag, key):
            return record("Note_UserSpecific/" + key, Note=write.reference(note.recordName),
                          IsPinned=write.field("INT64", flag))
        page = SimpleNamespace(moreComing=False, records=[a, b, c, pin(a, 1, "first"), pin(b, 1, "second"),
                                                        pin(b, 0, "second"), pin(c, 0, "last")])
        with patch.object(self.service.raw, "changes", return_value=[page]) as changes:
            rows = self.request("browse")["rows"]
            self.assertEqual([True, False, False], [row.get("pinned", False) for row in rows])
            self.assertEqual({"Note", "IsPinned"}, set(changes.call_args.kwargs["zone_req"].desiredKeys))

    def test_notes_provider_errors(self):
        for error, code in [(notes.NotesZoneNotFoundError, "notesUnavailable"), (notes.NotesAuthError, "consent"),
                            (notes.NotesRateLimited, "rate"), (notes.NotesApiError, "cloud")]:
            with patch.object(self.service.raw, "changes", side_effect=error("secret")), \
                    self.assertRaisesRegex(session.Failure, code):
                self.request("browse")
            self.assertFalse(self.session.sent)

    def device_record(self, title="晨间", body="看书📚", folder="private-folder", rich=False):
        from pyicloud.services.notes.protobuf import notes_pb2 as pb
        text = title + ("\n" + body if body else "")
        doc = validate_rich_document(base64.b64decode(encode_new_note(title, "").body))
        content = doc.document.note
        content.note_text = text
        total = len(text.encode("utf-16-le")) // 2
        content.timestamp.clock[0].replica_clock[0].clock = total
        content.substring[1].length = total
        del content.attribute_run[:]
        for index, line in enumerate(text.splitlines(keepends=True)):
            run = content.attribute_run.add(length=len(line.encode("utf-16-le")) // 2, timestamp=123)
            run.paragraph_style.paragraph_uuid = uuid4().bytes
            if index == 0:
                run.paragraph_style.style_type = pb.STYLE_TYPE_TITLE
                run.paragraph_style.writing_direction_paragraph = 1
            elif rich:
                run.font_weight = 1
        raw = gzip.compress(doc.SerializeToString(), mtime=0)
        def encrypted(b):
            return write.field("ENCRYPTED_BYTES", base64.b64encode(b).decode(), True)
        date = write.field("TIMESTAMP", 1700000000000)
        rec = record("Note/device", TitleEncrypted=encrypted(title.encode()), SnippetEncrypted=encrypted(body.encode()),
                     TextDataEncrypted=encrypted(raw), FoldersModificationDate=date, CreationDate=date,
                     Folder=write.reference(folder), Folders=write.field("REFERENCE_LIST", [write.reference(folder)["value"]]),
                     ModificationDate=date, PaperStyleType=write.field("INT64", 1), Deleted=write.field("INT64", 0),
                     ReplicaIDToNotesVersionDataEncrypted=encrypted(b"replica"))
        rec.recordName, rec.recordChangeTag = "private-record", "start"
        return rec

    def test_styled_phone_round_trip(self):
        from copy import deepcopy
        rec = self.device_record(body="看书📚\n第二段\n\n第三段", rich=True)
        raw = rec.fields.get_value("TextDataEncrypted")
        original = nd._document(raw)
        last = original.document.note.attribute_run[-1]
        last.link = "https://example.org/notes"
        last.underlined = 1
        last.font.font_name = "Arial"
        last.font.point_size = 19
        last.color.red, last.color.alpha = 0.3, 1
        last.highlight_color = 2
        raw = gzip.compress(original.SerializeToString())
        page = nd.read(raw, "unit", "fixture", "晨间")
        updated = deepcopy(page.lines)
        updated[0]["runs"][0]["text"] = "一起看书📚"
        updated[1].update(kind=103, done=True, indent=1)
        encoded = nd.encode(page, "上午", updated, {})
        result = nd.read(encoded, "unit", "fixture", "上午")
        self.assertEqual(result.lines, updated)
        self.assertEqual(result.proto.document.note.attribute_run[-1], last)
        self.assertEqual(result.proto.document.note.attribute_run[1].font_weight, 1)
        self.assertEqual(result.proto.document.note.attribute_run[1].paragraph_style.paragraph_uuid,
                         original.document.note.attribute_run[1].paragraph_style.paragraph_uuid)
        def checkbox(doc):
            return next(r.paragraph_style.checklist for r in doc.proto.document.note.attribute_run
                        if r.paragraph_style.HasField("checklist"))
        before = checkbox(result)
        again = deepcopy(updated)
        again[1]["done"] = False
        final = nd.read(nd.encode(result, "上午", again, {}), "unit", "fixture", "上午")
        self.assertTrue(before.done)
        self.assertFalse(final.lines[1]["done"])
        self.assertEqual(checkbox(final).uuid, before.uuid)
        self.assertNotEqual(final.proto.document.note.timestamp, result.proto.document.note.timestamp)
        self.assertEqual(final.proto.document.note.note_text, result.proto.document.note.note_text)

    def test_continued_autosave_keeps_one_actor_per_document(self):
        token = uuid4().hex
        actor = nd.local_actor(token, "a")
        self.assertEqual(actor, nd.local_actor(token, "a"))
        self.assertNotEqual(actor, nd.local_actor(token, "b"))
        self.assertNotEqual(actor, nd.local_actor(uuid4().hex, "a"))
        initial = nd.plain_line("写作练习 📚", 103)
        page = nd.read(nd.encode(nd.empty("记录"), "记录", [initial], {}, True), "unit", "a", "记录")
        first = page.proto.document.note.timestamp.clock[0].replica_uuid
        for index in range(310):
            line = nd.plain_line(f"{index} 📚 阅读 {index % 9} 篇" if index % 7 else "📘", 103)
            line["done"] = bool(index % 2)
            raw = nd.encode(page, "记录", [line], {}, actor=actor)
            page = nd.read(raw, "unit", "a", "记录")
            self.assertEqual(page.lines, [line])
        self.assertEqual([rep.replica_uuid for rep in page.proto.document.note.timestamp.clock], sorted([first, actor]))
        self.assertTrue(any(span.tombstone for span in page.proto.document.note.substring))
        with self.assertRaises(session.Failure):
            nd.local_actor("invalid", "a")

    def test_formatted_table_history_survives_cell_edits(self):
        t = objects.tables
        grid = [["花🌻类别", "位置"], ["", "参考链接"]]
        proto = t._load_table(base64.b64decode(t.encode_new_table(grid)))
        data = proto.mergable_data_object.mergeable_data_object_data
        cells = t._TableGraph(data).grid()
        first = cells[0][0].attribute_run[0]
        first.font_weight, first.length = 1, 3
        second = cells[0][0].attribute_run.add(length=2, underlined=1)
        second.link = "https://example.org/plant"
        last = cells[1][1].attribute_run[0]
        last.strikethrough, last.timestamp = 1, 111
        raw = gzip.compress(proto.SerializeToString(), mtime=0)
        view = objects.table_view(raw)
        self.assertFalse(view.get("readOnly"))
        self.assertEqual(view["cellStyles"][0][0][1]["link"], second.link)
        self.assertEqual(view["cellStyles"][0][0][0]["marks"], 1)
        actor = uuid4().bytes
        for i in range(265):
            grid[0][0] = f"花🌻{i}类别"
            grid[1][0] = "北京 🏡" if i % 2 else ""
            raw = base64.b64decode(objects.table_edit(raw, grid, actor))
        self.assertTrue(raw.startswith(nd.GZIP))
        result = t._load_table(raw).mergable_data_object.mergeable_data_object_data
        after = t._TableGraph(result).grid()
        self.assertEqual(len(result.text_timestamp.clock), 2)
        self.assertEqual(after[0][0].attribute_run[0].font_weight, 1)
        self.assertEqual(after[0][0].attribute_run[0].length, 6)
        self.assertEqual(after[0][0].attribute_run[1], second)
        self.assertEqual(after[1][1].attribute_run[0], last)
        self.assertEqual(objects.table_view(raw)["cells"], grid)
        self.assertTrue(any(span.tombstone for span in after[0][0].substring))

    def test_unverified_table_clock_keeps_the_grid_readable(self):
        t = objects.tables
        rows = [["表头", "📚"]]
        proto = t._load_table(base64.b64decode(t.encode_new_table(rows)))
        cell = t._TableGraph(proto.mergable_data_object.mergeable_data_object_data).grid()[0][0]
        cell.substring[1].char_id.replica_id = 42
        raw = base64.b64decode(t._encode_table(proto))
        view = objects.table_view(raw)
        self.assertEqual(view["cells"], rows)
        self.assertTrue(view["readOnly"])
        with self.assertRaises(ValueError):
            objects.table_edit(raw, [["修改", "📚"]])

    def test_phone_table_empty_extension_survives_edits_and_resize(self):
        t = objects.tables
        rows = [["咖啡", ""], ["", "📚"]]
        proto = t._load_table(base64.b64decode(objects._new_table(rows)))
        data = proto.mergable_data_object.mergeable_data_object_data
        data.MergeFromString(b"\x12\x00")
        title = t._TableGraph(data).grid()[0][0].attribute_run[0]
        title.timestamp = 123
        title.paragraph_style.style_type = 1
        title.link = "https://example.org/menu"
        raw = gzip.compress(proto.SerializeToString())
        view = objects.table_view(raw)
        self.assertEqual(view["cells"], rows)
        self.assertEqual(view["cellStyles"][0][0][0]["marks"], 1)
        self.assertFalse(view.get("readOnly"))
        actor = uuid4().bytes
        for values in ([["咖啡", "1", ""], ["", "📚", ""], ["", "", "🍋"]], [["咖啡", "2"]]):
            raw = base64.b64decode(objects.table_edit(raw, values, actor))
            self.assertTrue(raw.startswith(nd.GZIP))
            self.assertEqual(objects.table_view(raw)["cells"], values)
            saved = objects._load_table(raw)
            saved_data = saved.mergable_data_object.mergeable_data_object_data
            self.assertEqual(t._TableGraph(saved_data).grid()[0][0].attribute_run[0], title)
            clean = nd.pb.MergableDataProto()
            clean.CopyFrom(saved)
            clean.DiscardUnknownFields()
            self.assertNotEqual(saved, clean)
            clean.mergable_data_object.mergeable_data_object_data.MergeFromString(b"\x12\x00")
            self.assertEqual(saved, clean)

    def test_phone_compatibility_does_not_admit_unknown_data_or_malformed_graphs(self):
        t = objects.tables
        for problem in ("nonempty", "nested", "version", "axis", "trailing", "duplicate"):
            with self.subTest(problem=problem):
                proto = t._load_table(base64.b64decode(objects._new_table([["样本"]])))
                data = proto.mergable_data_object.mergeable_data_object_data
                data.MergeFromString(b"\x12\x01x" if problem == "nonempty" else b"\x12\x00")
                if problem == "nested":
                    t._TableGraph(data).grid()[0][0].MergeFromString(b"\x7a\x00")
                if problem == "version":
                    proto.mergable_data_object.version = 1
                if problem == "axis":
                    graph = t._TableGraph(data)
                    index = graph.root_references()["crRows"]
                    graph.entry(index, "ordered_set").ordered_set.ordering.array.attachment[0].index = 1
                if problem == "duplicate":
                    data.MergeFromString(b"\x12\x00")
                raw = gzip.compress(proto.SerializeToString()) + (b"x" if problem == "trailing" else b"")
                with self.assertRaises((ValueError, session.Failure)):
                    objects.table_view(raw)
                with self.assertRaises((ValueError, session.Failure)):
                    objects.table_edit(raw, [["文本"]])

    def test_old_empty_table_with_a_later_cell_edit_can_grow(self):
        t = objects.tables
        actor = b"\x00" * 16
        empty = [["", ""], ["", ""]]
        raw = base64.b64decode(t.encode_new_table(empty))
        # Reproduce the older client's save. A new text replica sorts before
        # the creator, whose clock still does not cover either axis.
        proto = t._load_table(raw)
        data = proto.mergable_data_object.mergeable_data_object_data
        stamp, clock = nd.reserve(data.text_timestamp, t._table_text_nodes(data), actor, 4)
        data.mergeable_data_object_uuid_item.append(actor)
        cell = t._TableGraph(data).grid()[0][0]
        nd.splice(cell, [(0, 0, 4)], stamp, clock)
        cell.note_text = "预定座位"
        cell.attribute_run.add(length=4)
        raw = base64.b64decode(t._encode_table(proto))
        with self.assertRaises(ValueError):
            t.encode_table_resize(raw, axis="row", action="insert", index=3)
        self.assertFalse(objects.table_view(raw).get("readOnly"))
        rows = [["预定座位", "", "时间"], ["", "12:00", ""], ["", "", ""], ["", "", ""], ["☕", "", ""]]
        raw = base64.b64decode(objects.table_edit(raw, rows, actor))
        saved = t._load_table(raw).mergable_data_object.mergeable_data_object_data
        self.assertEqual(t._TableGraph(saved).grid()[0][0], cell)
        self.assertEqual(objects.table_view(raw)["cells"], rows)
        self.assertEqual(len(saved.text_timestamp.clock), 2)
        self.assertEqual(len(saved.object_timestamp.clock), 2)
        self.assertEqual(data.text_timestamp.clock[1].replica_clock[0].clock, 0)
        self.assertEqual(saved.text_timestamp.clock[1].replica_clock[0].clock, 2)

    def test_empty_short_and_multi_editor_tables_keep_valid_axis_history(self):
        t = objects.tables
        actors = [uuid4().bytes, uuid4().bytes]
        for first in ("", "茶"):
            rows = [[first, "", ""], ["", "", ""]]
            raw = base64.b64decode(objects._new_table(rows))
            self.assertTrue(t.encode_table_resize(raw, axis="column", action="insert", index=4))
            for i, actor in enumerate(actors):
                rows[1][i] = "🍊"
                raw = base64.b64decode(objects.table_edit(raw, rows, actor))
            for i in range(12):
                rows = rows[:2] if i % 2 else rows + [["额外", "", ""]]
                raw = base64.b64decode(objects.table_edit(raw, rows, actors[i % 2]))
                self.assertEqual(objects.table_view(raw)["cells"], rows)
            proto = t._load_table(raw)
            data = proto.mergable_data_object.mergeable_data_object_data
            self.assertEqual(len(data.text_timestamp.clock), 3)
            self.assertEqual(len(data.object_timestamp.clock), 3)
        graph = t._TableGraph(data)
        axis, _ = t._checked_axis(graph, graph.root_references()["crColumns"])
        axis.ordering.array.contents.substring[1].char_id.clock = 100
        invalid = base64.b64decode(t._encode_table(proto))
        self.assertTrue(objects.table_view(invalid)["readOnly"])
        with self.assertRaises(ValueError):
            objects.table_edit(invalid, rows[:1], actors[0])

    def test_draft_preview_resolves_only_an_unchanged_table(self):
        old = dict(kind="preview", key=uuid4().hex, name="表格（仅预览）", version=uuid4().hex)
        current = dict(old, kind="table", name="表格", cells=[["旧值"]])
        resolved = objects.resolve_previews([old], [current])
        self.assertEqual(resolved, [current])
        self.assertNotIn("cells", old)
        for invalid in (dict(old, key=uuid4().hex), dict(old, version=uuid4().hex), dict(old, cells=[["替换"]]),
                        dict(old, name="手写内容")):
            self.assertEqual(objects.resolve_previews([invalid], [current]), [invalid])
        page = nd.empty("档案")
        page.links[old["key"]] = nd.pb.AttachmentInfo(attachment_identifier="example", type_uti=objects.TABLE_UTI)
        links, ops, uploads = objects.prepare(page, [current], "local", resolved, 123)
        self.assertEqual((links, ops, uploads), (page.links, [], {}))
        with self.assertRaisesRegex(session.Failure, "conflict"):
            objects.prepare(page, [dict(current, version=uuid4().hex)], "local", resolved, 123)

    def test_multi_paragraph_native_run_noop(self):
        from copy import deepcopy
        rec = self.device_record(body="香蕉🍌\n梨\n西瓜", rich=True)
        doc = nd._document(rec.fields.get_value("TextDataEncrypted"))
        runs = doc.document.note.attribute_run
        runs[1].length += runs[2].length
        del runs[2]
        raw = gzip.compress(doc.SerializeToString(), mtime=12345)
        page = nd.read(raw, "unit", "fixture", "晨间")
        lines = deepcopy(page.lines)
        self.assertEqual(nd.encode(page, "晨间", lines, {}), raw)
        lines[-1]["runs"][0]["text"] += "🍉"
        readback = nd.read(nd.encode(page, "晨间", lines, {}), "unit", "fixture", "晨间")
        self.assertEqual(runs[1], readback.proto.document.note.attribute_run[1])
        self.assertEqual(lines, readback.lines)

    def test_rich_line_boundaries(self):
        from copy import deepcopy
        for text in ("", "\n", "\n\n", "示例\n", "中文🙂\n\n空白段\n", "表情🙂\t📙"):
            with self.subTest(text=text):
                lines = [nd.plain_line(t) for t in text.split("\n")]
                lines[-1].update(kind=103, done=False)
                page = nd.empty("清单")
                saved = nd.read(nd.encode(page, "清单", lines, {}, True), "unit", "fixture", "清单")
                self.assertEqual(nd.content(saved.lines), text)
                self.assertEqual(saved.lines, lines)
                edited = deepcopy(lines)
                edited[-1]["done"] = True
                again = nd.read(nd.encode(saved, "清单", edited, {}), "unit", "fixture", "清单")
                self.assertEqual(again.lines, edited)

    def test_rich_phone_capabilities(self):
        rec = self.device_record(rich=True)
        with patch.object(self.service, "_lookup_note_record", return_value=rec), \
                patch.object(self.service, "_folder_name", return_value=None), \
                patch.object(self.service, "_verify_note_source_folder"):
            row = self.request("open", structured=True)["selected"]
            self.assertTrue(row["editable"] and row["movable"])
            self.assertEqual(1, row["paper"]["lines"][0]["runs"][0]["marks"])
            self.assertNotIn("private-record", json.dumps(row))
            rec.fields["TextDataEncrypted"] = rec.fields["SnippetEncrypted"]
            row = self.request("open", structured=True)["selected"]
            self.assertFalse(row["editable"])
            self.assertTrue(row["movable"])
            self.assertEqual("history", row["issue"])
            rec.publicPermission = "READ_ONLY"
            row = self.request("open", structured=True)["selected"]
            self.assertFalse(row.get("movable") or row["editable"])
            with self.assertRaises(session.Failure):
                self.request("trash", structured=True)
            self.assertFalse(self.session.sent)

    def test_unfamiliar_history_keeps_styles_visible_without_mutating(self):
        rec = self.device_record(body="图书馆📚\n走路", rich=True)
        doc = nd._document(rec.fields.get_value("TextDataEncrypted"))
        doc.document.note.substring[1].child.append(2)
        raw = gzip.compress(doc.SerializeToString())
        rec.fields["TextDataEncrypted"] = type(rec.fields["TextDataEncrypted"]).model_validate(
            write.field("ENCRYPTED_BYTES", objects.b64(raw), True))
        self.assertEqual(rec.fields.get_value("TextDataEncrypted"), raw)
        with patch.object(self.service, "_lookup_note_record", return_value=rec), \
                patch.object(self.service, "_folder_name", return_value=None), \
                patch.object(self.service, "_verify_note_source_folder"):
            row = self.request("open", structured=True)["selected"]
            self.assertFalse(row["editable"])
            self.assertTrue(row["movable"])
            self.assertEqual(row["paper"]["lines"][0]["runs"], [dict(text="图书馆📚", marks=1)])
            self.assertEqual(row["issue"], "history")
        _, page = nd.preview(raw, "unit", "fixture", "晨间")
        with self.assertRaisesRegex(session.Failure, "readonly"):
            nd.encode(page, page.title, page.lines, {})
        self.assertFalse(self.session.sent)

    def test_table_and_media_payloads(self):
        from pyicloud.services.notes import table_encoding as tables
        cells = [["物品", "件数"], ["帽子👒", "1"]]
        tab = dict(kind="table", key=uuid4().hex, cells=cells)
        file = dict(kind="file", key=uuid4().hex, name="test.txt", data=objects.b64(b"fiction"))
        lines = [nd.plain_line(nd.OBJECT) for _ in range(2)]
        for line, item in zip(lines, [tab, file]):
            line["runs"][0]["piece"] = item["key"]
        clean, values = nd.normalize(dict(lines=lines, objects=[tab, file]), nd.content(lines))
        page = nd.empty("记录")
        links, ops, uploads = objects.prepare(page, [], "fixture", values, 10000)
        self.assertEqual(list(uploads.values()), [b"fiction"])
        self.assertEqual([o["record"]["recordType"] for o in ops], ["Attachment", "Media", "Attachment"])
        raw = base64.b64decode(ops[0]["record"]["fields"]["MergeableDataEncrypted"]["value"])
        cells[1][1] = "10"
        cells.append(["雨伞", "1"])
        changed = base64.b64decode(objects.table_edit(raw, cells))
        self.assertEqual(tables.table_cells(changed), tuple(map(tuple, cells)))
        self.assertEqual(tables.table_cells(raw)[1][1], "1")
        saved = nd.read(nd.encode(page, "记录", clean, links, True), "unit", "fixture", "记录")
        self.assertEqual(list(saved.links.values()), list(links.values()))
        with self.assertRaises(session.Failure):
            nd.normalize(dict(lines=lines, objects=[file, tab]), nd.content(lines))
        with self.assertRaises(session.Failure):
            nd.normalize(dict(lines=[nd.plain_line(nd.OBJECT)], objects=[]), nd.OBJECT)
        with self.assertRaises(session.Failure):
            objects.prepare(page, [], "fixture", [dict(file, name="../bad.txt")], 10000)
        with self.assertRaisesRegex(session.Failure, "conflict"):
            objects.prepare(page, [], "fixture", [dict(file, version=uuid4().hex)], 10000)

    def test_note_asset_requires_receipt_and_one_matching_reservation(self):
        raw = b"sample"
        receipt = dict(fileChecksum="test", referenceChecksum="test", wrappingKey="test", size=len(raw))
        token = dict(tokens=[dict(url="https://fixture.icloud-content.com.cn/object")])
        client = self.service.raw._client
        with patch.object(client, "raw_post", return_value=token), patch.object(structured.requests, "post") as send:
            res = send.return_value.__enter__.return_value
            res.status_code = 200
            res.json.return_value = dict(singleFile=receipt)
            with self.assertRaisesRegex(session.Failure, "incomplete"):
                structured._upload(client, "new", raw)
            receipt["receipt"] = "single"
            self.assertEqual(receipt, structured._upload(client, "new", raw))
            self.assertFalse(send.call_args.kwargs["allow_redirects"])
            self.assertEqual({"Content-Type": "application/octet-stream"}, send.call_args.kwargs["headers"])
            token['tokens'][0]['url'] = "https://example.org/bad"
            with self.assertRaisesRegex(session.Failure, "blocked"):
                structured._upload(client, "new", raw)
            self.assertEqual(2, send.call_count)

        upload = SimpleNamespace(method="POST", url=self.root + session.NOTES_DB + "assets/upload", body=json.dumps(
            dict(tokens=[dict(recordType="Media", fieldName="Asset", recordName="new")], zoneID=objects.ZONE)))
        modify = SimpleNamespace(method="POST", url=self.root + session.NOTES_DB + "records/modify")
        with patch.object(client._http, "_send_mutation_once") as adapter:
            with notes.one_write(self.service, self.session, {"new"}):
                with self.assertRaisesRegex(session.Failure, "blocked"):
                    client._http._send_mutation_once(None, modify, {})
                client._http._send_mutation_once(None, upload, {})
                with self.assertRaisesRegex(session.Failure, "blocked"):
                    client._http._send_mutation_once(None, upload, {})
                client._http._send_mutation_once(None, modify, {})
                with self.assertRaisesRegex(session.Failure, "replay"):
                    client._http._send_mutation_once(None, modify, {})
            self.assertEqual(2, adapter.call_count)

    def test_atomic_ack(self):
        ops = [objects.operation("Note", "note", "folder", {}, "previous"),
               objects.operation("Attachment", "child", "note", {})]
        receipts = [dict(recordName=r["record"]["recordName"], recordType=r["record"]["recordType"],
                         recordChangeTag="next") for r in ops]
        def post(path, payload, **kwargs):
            self.assertTrue(payload["atomic"] and kwargs["require_no_retry"] and not kwargs["allow_redirects"])
            self.assertEqual("/records/modify", path)
            self.session.sent = True
            return dict(records=receipts)
        with patch.object(self.service.raw._client, "raw_post", side_effect=post):
            versions = structured._send(self.service, self.session, notes.one_write, ops, {})
            self.assertEqual(versions["child"], "next")
            self.session.sent = False
            receipts.pop()
            with self.assertRaisesRegex(session.Failure, "uncertain"):
                structured._send(self.service, self.session, notes.one_write, ops, {})

    def test_native_edit_roundtrip(self):
        from wc_native_note import _document, _edit, inspect
        for before, after in [("看书📚", "看书📚，去公园"), ("一二三", "一🚌三"), ("明天", ""),
                              ("", "正文"), ("第一行\n", "\n第二行\n"), ("甲乙", "前甲乙"), ("留下", "留")]:
            with self.subTest(body=after):
                rec = self.device_record(body=before)
                with patch.object(self.service, "_lookup_note_record", return_value=rec), \
                        patch.object(self.service, "_folder_name", return_value=None), patch.object(self.service, "_verify_note_source_folder"):
                    note = self.service.get(rec.recordName)
                    native = inspect(self.service, rec, note)
                self.assertTrue(native.editable)
                self.assertEqual(native.body, before)
                first = native.document.document.note.attribute_run[0].SerializeToString()
                _edit(native, note.title, after)
                data = _document(gzip.compress(native.document.SerializeToString()))
                self.assertEqual(data.document.note.note_text, note.title + "\n" + after)
                self.assertEqual(first, data.document.note.attribute_run[0].SerializeToString())
                _edit(native, "旅行", after + "！")
                data = _document(gzip.compress(native.document.SerializeToString()))
                self.assertEqual(data.document.note.note_text, "旅行\n" + after + "！")

    def test_native_paragraph_boundaries(self):
        from wc_native_note import _document, _edit, inspect
        from pyicloud.services.notes.protobuf import notes_pb2 as pb
        rec = self.device_record(title="标题", body="湖畔骑行\n终点")
        with patch.object(self.service, "_lookup_note_record", return_value=rec), \
                patch.object(self.service, "_folder_name", return_value=None), patch.object(self.service, "_verify_note_source_folder"):
            snapshot = inspect(self.service, rec, self.service.get(rec.recordName))
        final_id = snapshot.document.document.note.attribute_run[-1].paragraph_style.paragraph_uuid
        for heading, body in [("标题", "湖畔\n骑行\n终点"), ("标题", "湖畔骑行\n终点"),
                              ("标", "题\n湖畔骑行\n终点"), ("标题", "湖畔📚\n\n骑行\n终点")]:
            with self.subTest(title=heading, paragraphs=body.count("\n")):
                _edit(snapshot, heading, body)
                visible = _document(gzip.compress(snapshot.document.SerializeToString())).document.note
                self.assertEqual(visible.note_text, heading + "\n" + body)
                ids, offset = [], 0
                encoded = visible.note_text.encode("utf-16-le")
                for run in visible.attribute_run:
                    end = offset + run.length * 2
                    fragment = encoded[offset:end].decode("utf-16-le")
                    self.assertNotIn("\n", fragment[:-1])
                    if offset == 0 or encoded[offset - 2:offset] == b"\n\x00":
                        ids.append(run.paragraph_style.paragraph_uuid)
                    self.assertEqual(run.paragraph_style.paragraph_uuid, ids[-1])
                    if len(ids) > 1 and run.paragraph_style.HasField("style_type"):
                        self.assertNotEqual(run.paragraph_style.style_type, pb.STYLE_TYPE_TITLE)
                    offset = end
                self.assertEqual(len(set(ids)), len(ids))
                self.assertEqual(ids[-1], final_id)

    def test_native_read_write_move(self):
        initial = self.device_record()
        for action in ("open", "update", "trash", "restore"):
            with self.subTest(action=action):
                self.session.sent = False
                source = self.device_record(folder=notes.TRASH) if action == "restore" else initial
                destination = notes.TRASH if action == "trash" else "private-folder"
                target = self.device_record(body="一起看书📚" if action == "update" else "看书📚", folder=destination)
                target.recordChangeTag = "after"
                def submit(record, folder, fields):
                    self.assertIs(record, source)
                    self.assertEqual(folder, destination)
                    self.assertEqual(fields["PaperStyleType"].value, 1)
                    self.assertEqual(base64.b64decode(fields["ReplicaIDToNotesVersionDataEncrypted"].value), b"replica")
                    raw = base64.b64decode(fields["TextDataEncrypted"].value)
                    if action != "update":
                        self.assertEqual(raw, source.fields.get_value("TextDataEncrypted"))
                    else:
                        self.assertEqual(notes.native._document(raw).document.note.note_text, "晨间\n一起看书📚")
                    self.session.sent = True
                    return SimpleNamespace(id=source.recordName, record_change_tag="after")
                args = dict(title="晨间", body="一起看书📚") if action == "update" else {}
                if action == "restore":
                    args["folder"] = self.folder
                with patch.object(self.service, "_lookup_note_record", side_effect=[source, target]), \
                        patch.object(self.service, "_folder_name", return_value=None), patch.object(self.service, "_verify_note_source_folder"), \
                        patch.object(self.service, "_verify_private_folder_chain"), \
                        patch.object(self.service, "_submit_note_update", side_effect=submit):
                    row = self.request(action, **args)["selected"]
                    self.assertTrue(row["movable"] and row["editable"] and row["isPrivate"])
                    self.assertEqual(row["trash"], action == "trash")
                    self.assertEqual(self.session.sent, action != "open")

    def test_native_protection(self):
        for kind in ("stale", "shared", "folder", "unrecognised", "locked", "styled", "truncated"):
            with self.subTest(kind=kind):
                rec = self.device_record(rich=kind == "styled")
                if kind == "shared":
                    rec.publicPermission = "READ_ONLY"
                if kind == "folder":
                    del rec.fields["Folders"]
                if kind == "unrecognised":
                    rec.fields["Other"] = rec.fields["PaperStyleType"]
                if kind == "locked":
                    rec.recordType = "PasswordProtectedNote"
                if kind == "truncated":
                    rec.fields["TextDataEncrypted"] = rec.fields["SnippetEncrypted"]
                with patch.object(self.service, "_lookup_note_record", return_value=rec), \
                        patch.object(self.service, "_folder_name", return_value=None), patch.object(self.service, "_verify_note_source_folder"), \
                        self.assertRaises(session.Failure):
                    self.request("update", version="old" if kind == "stale" else read.opaque(
                        "revision", "unit", "private-record", "start"), title="晨间", body="测试")
                self.assertFalse(self.session.sent)
        for bad in (gzip.compress(b"x" * (notes.native.LIMIT + 1)), gzip.compress(b"x") + b"trailing"):
            with self.assertRaises(ValueError):
                notes.native._document(bad)

    def test_plain_replica_metadata(self):
        source = self.item()
        raw = encode_new_note(source.title, notes.body_text(source)).body
        extended = record("Note/unit", TextDataEncrypted=write.field("ENCRYPTED_BYTES", raw, True),
                          PaperStyleType=write.field("INT64", 2))
        verified = []
        with patch.object(self.service, "_require_write_note", return_value=(extended, source.folder_id)):
            row = notes.detail(self.service, source, self.maps, verified)
        self.assertTrue(row["editable"] and row["movable"])
        self.assertEqual([extended], verified)
        with patch.object(self.service, "_existing_write_fields", return_value={}), \
                patch.object(self.service, "_submit_note_update") as submit:
            notes.update_extended(self.service, extended, source.folder_id, "New title", "New body")
        original, folder, fields = submit.call_args.args
        self.assertIs(original, extended)
        self.assertEqual(folder, source.folder_id)
        self.assertEqual(2, fields["PaperStyleType"].value)
        parsed = notes.validate_plain_document(base64.b64decode(fields["TextDataEncrypted"].value))
        self.assertIn("New body", parsed.document.note.note_text)

    def test_styled_body_and_move(self):
        def data(value):
            rich = RichNoteBody(paragraphs=(NoteParagraph(runs=(NoteTextRun(text=value, bold=True),)),))
            return base64.b64decode(encode_new_note("First", rich).body)

        source = self.item()
        confirmed = self.item("final", body="Text")
        def record_for(name, tag, **kwargs):
            raw = data("Test" if tag == "start" else "Text")
            return SimpleNamespace(fields=SimpleNamespace(get_value=lambda _: raw)), source.folder_id
        self.enterContext(patch.object(self.service, "_require_write_note", side_effect=record_for))
        self.enterContext(patch.object(self.service, "get", side_effect=[source, source, confirmed]))
        row = self.request("open")["selected"]
        self.assertTrue(row["movable"] and row["editable"] and row["inlineEdit"])
        def change(name, *, old, new, expected_change_tag):
            self.assertEqual("start", expected_change_tag)
            patched = replace_inline_note_text(data("Test"), old, new)
            doc = validate_rich_document(base64.b64decode(patched.body)).document.note
            self.assertEqual(doc.note_text, confirmed.text)
            self.assertEqual(doc.attribute_run, validate_rich_document(data("Text")).document.note.attribute_run)
            self.session.sent = True
            return SimpleNamespace(id=name, record_change_tag="final")
        with patch.object(self.service, "replace_note_text", side_effect=change):
            self.assertEqual(self.request("update", title="First", body="Text")["selected"]["body"], "Text")
        for before, after in [("树", "一棵树"), ("湖边风景", "湖边"), ("BB", "BBB")]:
            old, new = notes.text_change(before, after)
            self.assertEqual(before.replace(old, new, 1), after)

    def test_create_private_folder_readback(self):
        key = self.maps.add("folder", "fixture-folder")
        def create(title):
            self.session.sent = True
            return SimpleNamespace(id="fixture-folder")
        with patch.object(self.service, "create_folder", side_effect=create), patch.object(notes, "catalog",
                return_value={"folders": [dict(id=key, isPrivate=True, name="灵感", parent=None, trash=False)], "rows": []}):
            result = notes.dispatch(self.api, "CN", "unit", dict(action="createFolder", handle=self.maps.seal(), title="灵感"))
            self.assertEqual(result["createdFolder"], key)

    def test_private_selection(self):
        self.mock_note(self.item())
        row = self.request("open")["selected"]
        self.assertEqual(row["body"], "Test")
        self.assertTrue(row["editable"])
        self.assertNotIn("private-record", json.dumps(row))
        self.assertNotEqual(row["version"], "start")
        self.assertFalse(self.session.sent)

    def test_unsupported(self):
        self.mock_note(self.item(), unsupported=True)
        self.assertFalse(self.request("open")["selected"]["editable"])
        self.mock_note(self.item("other"))
        with self.assertRaisesRegex(session.Failure, "conflict"):
            self.request("update", title="First", body="Changed")
        self.assertFalse(self.session.sent)

    def test_single_send(self):
        client = self.service.raw._client._http
        request = SimpleNamespace(url=self.root + session.NOTES_DB + "records/modify", method="POST")
        for invalid in ("https://another.icloud.com.cn", "https://example.invalid"):
            with self.assertRaisesRegex(session.Failure, "blocked"), notes.one_write(self.service, self.session):
                client._send_mutation_once(None, SimpleNamespace(url=invalid + session.NOTES_DB + "records/modify",
                                                                 method="POST"), {})
        with patch.object(client, "_send_mutation_once", return_value=None) as method, \
                notes.one_write(self.service, self.session):
            client._send_mutation_once(None, request, {})
            self.assertTrue(method.call_args.args[2]["verify"])
            with self.assertRaisesRegex(session.Failure, "replay"):
                client._send_mutation_once(None, request, {})
            method.assert_called_once()

    def test_sdk_reaches_checked_adapter(self):
        # Exercise the real SDK serialization and its no-retry path. No network adapter runs.
        import requests
        with requests.Session() as local:
            local.trust_env = False
            service = NotesService(self.root, local, {})
            api = SimpleNamespace(session=self.session, notes=service)
            query = dict(action="create", handle=self.maps.seal(), folder=self.folder, title="Test", body="")
            with patch.object(service, "_verify_private_folder_chain"), \
                    patch.object(service.raw._client._http, "_send_mutation_once", side_effect=OSError()) as send, \
                    self.assertRaisesRegex(session.Failure, "uncertain"):
                notes.dispatch(api, "CN", "unit", query)
            self.assertTrue(self.session.sent)
            send.assert_called_once()
            request = send.call_args.args[1]
            self.assertTrue(request.url.startswith(self.root + session.NOTES_DB + "records/modify"))
            self.assertEqual(json.loads(request.body)["operations"][0]["operationType"], "create")

    def test_write_and_readback(self):
        for action, dest, method in (("create", "private-folder", "create_note"), ("update", "private-folder", "update_note"),
                                     ("move", "new-folder", "move_note"), ("trash", notes.TRASH, "trash_note"),
                                     ("restore", "new-folder", "restore_note")):
            with self.subTest(action=action):
                self.session.sent = False
                source = self.item(folder=notes.TRASH if action == "restore" else "private-folder")
                text = action in ("create", "update")
                confirmed = self.item("final", body="New" if text else "Test", folder=dest)
                self.mock_note(confirmed if action == "create" else source, confirmed)
                args = dict(title="First", body="New") if text else {}
                if action in ("create", "move", "restore"):
                    args.update(folder=self.folder if action == "create" else self.destination)
                def write_one(*values, **kwargs):
                    self.session.sent = True
                    if action != "create":
                        self.assertEqual("start", kwargs["expected_change_tag"])
                    return SimpleNamespace(id=confirmed.id, record_change_tag="final")
                with patch.object(self.service, method, side_effect=write_one) as send:
                    row = self.request(action, **args)["selected"]
                    send.assert_called_once()
                    self.assertEqual(row["trash"], action == "trash")
                    self.assertEqual(row["body"], "New" if text else "Test")

    def test_mismatch(self):
        self.mock_note(self.item(), self.item("final", body="Other value"))
        def submit(*values, **kwargs):
            self.session.sent = True
            return SimpleNamespace(id="private-record", record_change_tag="final")
        with patch.object(self.service, "update_note", side_effect=submit), self.assertRaisesRegex(session.Failure, "uncertain"):
            self.request("update", title="First", body="Changed")


if __name__ == "__main__":
    unittest.main()
