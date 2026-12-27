"""One version-checked CloudKit edit and readback. Never replay a modify after an error."""
import base64
from datetime import date, datetime, time, timezone
import hashlib
import json
import math
import re
import time as clock
from urllib.parse import urlsplit
from uuid import UUID, uuid4

from pyicloud.common.cloudkit import CKModifyOperation, CKRecord
from pyicloud.services.reminders._constants import _REMINDERS_ZONE_REQ
from pyicloud.services.reminders._protocol import (
    _as_raw_id, _encode_urgent_presentation_alarms, _merge_resolution_token_map,
)
from pyicloud.services.reminders._writes import RemindersWriteAPI
import wc_rules
from tzlocal import get_localzone, get_localzone_name
from wc_read import CloudSnapshot, opaque
from wc_sections import ASSET, CHECKSUM, encode_change
from wc_session import Failure

EDITABLE = {"title", "notes", "completed", "priority", "flagged", "dueDate", "time",
            "urgent", "tags", "url", "location", "image", "destination", "repeat"}


def require(condition, code="input"):
    if not condition:
        raise Failure(code)


def field(kind, value, encrypted=False):
    result = {"type": kind, "value": value}
    if encrypted:
        result["isEncrypted"] = True
    return result


def reference(name):
    return field("REFERENCE", {"recordName": name, "action": "VALIDATE"})


def new_id():
    return str(uuid4()).upper()


def operation(name, changes, current=None, parent=None):
    require("/" in name and changes)
    if current is not None:
        require(current.recordName == name and current.recordChangeTag, "conflict")
    record = RemindersWriteAPI._write_record(
        record_name=name, record_type=name.split("/")[0], fields=changes,
        record_change_tag=current.recordChangeTag if current else None, parent_record_name=parent)
    return CKModifyOperation(operationType="update" if current else "create", record=record)


def resolution(current, changes, extra=()):
    existing = current.fields.get_value("ResolutionTokenMap") if current else None
    if existing:
        try:
            require(isinstance(json.loads(existing)["map"], dict), "complex")
        except (KeyError, ValueError, TypeError):
            raise Failure("complex") from None
    tokens = [k[0].lower() + k[1:] for k in changes if k not in ("Imported", "Deleted")]
    if changes.get("Deleted", {}).get("value") == 1:
        tokens.append("deleted")
    changes["ResolutionTokenMap"] = field("STRING", _merge_resolution_token_map(existing, tokens + list(extra)))


def validate_patch(patch):
    require(isinstance(patch, dict) and bool(patch) and not patch.keys() - EDITABLE)
    for k in ("flagged", "urgent", "completed"):
        if k in patch:
            require(type(patch[k]) is bool)
    if patch.get("repeat") is not None:
        wc_rules.parts(patch["repeat"])
    if "priority" in patch:
        require(type(patch["priority"]) is int and patch["priority"] in (0, 1, 5, 9))
    if "title" in patch:
        t = patch["title"]
        require(isinstance(t, str) and t.strip() and len(t) <= 256 and not any(ord(c) < 32 for c in t))
    if "notes" in patch:
        require(isinstance(patch["notes"], str) and len(patch["notes"]) <= 4096 and "\0" not in patch["notes"])
    if "url" in patch:
        url = patch["url"]
        require(isinstance(url, str) and len(url) <= 4096)
        if url:
            parsed = urlsplit(url)
            require(parsed.scheme in ("http", "https") and parsed.hostname and parsed.username is None
                    and not any(c.isspace() for c in url), "url")
    if "tags" in patch:
        tags = patch["tags"]
        require(isinstance(tags, list) and len(tags) <= 32 and
                all(isinstance(t, str) and re.fullmatch(r"[\w-]{1,64}", t) for t in tags) and
                len({t.casefold() for t in tags}) == len(tags), "tags")
    if patch.get("location") is not None:
        loc = patch["location"]
        require(isinstance(loc, dict) and isinstance(loc.get("name"), str) and
                0 < len(loc["name"].strip()) <= 160 and type(loc.get("leaving")) is bool and
                all(type(loc.get(k)) in (int, float) and math.isfinite(loc[k]) for k in ("lat", "lon", "radius"))
                and abs(loc["lat"]) <= 90 and abs(loc["lon"]) <= 180 and 50 <= loc["radius"] <= 10000, "location")
    require(("dueDate" in patch) == ("time" in patch), "date")


def schedule(due, at):
    if not due:
        require(due is None and at is None, "date")
        return None, False
    try:
        day = date.fromisoformat(due)
        require(1900 <= day.year <= 4000, "date")
        if at is None:
            return datetime.combine(day, time.min, timezone.utc), True
        require(isinstance(at, str) and re.fullmatch(r"\d\d:\d\d", at), "date")
        wall = datetime.combine(day, time.fromisoformat(at), get_localzone())
        require(wall.utcoffset() == wall.replace(fold=1).utcoffset() and
                wall.astimezone(timezone.utc).astimezone(get_localzone()) == wall, "date")
        return wall, False
    except (TypeError, ValueError):
        raise Failure("date") from None


def date_trigger(when):
    parts = dict(era=1, year=when.year, month=when.month, day=when.day,
                 hour=when.hour, minute=when.minute, second=0, timeZone={"identifier": get_localzone_name()})
    data = base64.b64encode(json.dumps(parts, separators=(",", ":")).encode()).decode("ascii")
    return {"Type": field("STRING", "Date"), "DateComponentsData": field("BYTES", data)}


def location_trigger(loc):
    return {"Type": field("STRING", "Location"),
            "Title": field("STRING", loc["name"], True), "Address": field("STRING", loc["name"], True),
            "Latitude": field("DOUBLE", float(loc["lat"]), True),
            "Longitude": field("DOUBLE", float(loc["lon"]), True),
            "LocationUID": field("STRING", new_id()),
            "Proximity": field("INT64", 2 if loc["leaving"] else 1),
            "Radius": field("DOUBLE", float(loc["radius"])), "ReferenceFrameString": field("STRING", "1", True)}


class Change:
    def __init__(self, snapshot, request):
        self.snapshot = snapshot
        self.mode, self.patch = request["action"], request.get("patch") or {}
        self.source = snapshot.lists.get(request["sourceId"])
        require(self.source and self.source.recordChangeTag, "target")
        self.ops, self.fields = [], {}
        self.list_changes = {}
        self.section_only = self.section_data = self.section_id = None
        self.parent = self.date_alarm = None
        self.row = {}
        self.item = self.record = None
        self.now = int(clock.time() * 1000)
        self.destination = request["sourceId"]
        if self.mode == "create":
            request_id = UUID(request["requestId"])
            require(request_id.version == 4 and request.get("id") is None and "title" in self.patch)
            self.name = "Reminder/" + str(request_id).upper()
            self.key = snapshot.key(self.name)
            require(self.name not in snapshot.records, "conflict")
            self.parent = self.source.recordName
            self.fields.update(Imported=field("INT64", 0), Deleted=field("INT64", 0),
                               CreationDate=field("TIMESTAMP", self.now), List=reference(self.parent),
                               Completed=field("INT64", 0), AllDay=field("INT64", 0),
                               Priority=field("INT64", 0), Flagged=field("INT64", 0))
            if request.get("parentId"):
                parent = snapshot.items.get(request["parentId"])
                require(parent and parent.list_id == self.parent and not parent.parent_reminder_id and
                        parent.record_change_tag and snapshot.rows[request["parentId"]]["editable"]
                        and snapshot.rows[request["parentId"]]["version"] == request.get("parentVersion"), "conflict")
                self.fields["ParentReminder"] = reference(parent.id)
            else:
                self.manual_order(self.source, add=True)
        else:
            require(self.mode in ("edit", "delete"))
            self.key = request["id"]
            self.item = snapshot.items.get(self.key)
            self.row = snapshot.rows.get(self.key)
            require(self.row and self.item and self.item.list_id == self.source.recordName
                    and self.row["version"] == request.get("version"), "conflict")
            require(self.row["editable"], "readonly")
            self.name = self.item.id
            self.record = snapshot.records[self.name]
        if self.row.get("recurring"):
            require(self.mode == "edit" and not {"completed", "destination"}.intersection(self.patch), "readonly")
            if self.row.get("repeat") is None:
                require(not {"repeat", "time", "dueDate", "location", "urgent"}.intersection(self.patch), "complex")
        if self.mode == "delete":
            require(not self.patch and not self.row["hasChildren"], "children")
            self.clear_membership()
            self.fields["Deleted"] = field("INT64", 1)
            if not self.item.parent_reminder_id:
                self.manual_order(self.source, add=False)
        elif isinstance(self.patch, dict) and set(self.patch) == {"section"}:
            require(self.mode == "edit" and self.row["canSection"], "sections")
            self.section_only = True
            self.change_section(self.patch["section"])
        else:
            validate_patch(self.patch)
            self.base()

    def clear_membership(self):
        source = self.source.recordName
        require(self.snapshot.documents[source] is not None, "sections")
        if (source, self.name) in self.snapshot.memberships:
            require(self.row["canSection"], "sections")
            self.change_section(None)

    def change_section(self, choice):
        source = self.source.recordName
        sections = self.snapshot.sections[source]
        raw = None
        if choice is not None:
            require(isinstance(choice, dict), "sections")
            if set(choice) == {"id", "version"}:
                existing = sections.get(choice["id"])
                require(existing and existing.recordChangeTag and opaque(existing.recordChangeTag) == choice["version"],
                        "conflict")
                raw = _as_raw_id(existing.recordName, "ListSection")
            else:
                require(set(choice) == {"name"} and isinstance(choice["name"], str), "input")
                title = choice["name"].strip()
                require(0 < len(title) <= 64 and all(ord(c) >= 32 for c in title), "input")
                require(not any((s.fields.get_value("DisplayName") or "").casefold() == title.casefold()
                                for s in sections.values()), "conflict")
                raw = new_id()
                values = dict(CreationDate=field("TIMESTAMP", self.now), Imported=field("INT64", 0),
                              Deleted=field("INT64", 0), DisplayName=field("STRING", title, True),
                              List=reference(source))
                resolution(None, values, ["minimumSupportedVersion"])
                self.ops.append(operation("ListSection/" + raw, values, parent=source))
            self.section_id = self.snapshot.key("ListSection/" + raw)
        require(self.section_id != self.row.get("sectionId"), "conflict")
        self.section_data = encode_change(self.snapshot.documents[source], _as_raw_id(self.name, "Reminder"), raw)

    def manual_order(self, target, add):
        # A default list can omit SortingStyle while still having an inline order.
        if target.fields.get_value("SortingStyle") != "manual" and target.fields.get_value("ReminderIDs") is None:
            return
        require(not target.fields.get_value("ReminderIDsAsset"), "complex")
        values = self.snapshot.service._mapper.reminder_ids_for_list_record(target)
        key = _as_raw_id(self.name, "Reminder")
        if add:
            require(key not in values, "conflict")
            values.append(key)
        elif key in values:
            values.remove(key)
        else:
            return
        self.list_changes.setdefault(target.recordName, {})["ReminderIDs"] = field(
            "STRING", json.dumps(values, separators=(",", ":")))

    def base(self):
        p = self.patch
        if "destination" in p:
            target = self.snapshot.lists.get(p["destination"])
            require(self.item and target and target.recordChangeTag and target != self.source and
                    not self.item.parent_reminder_id and not self.row["hasChildren"], "target")
            self.clear_membership()
            require(self.snapshot.documents[target.recordName] is not None, "sections")
            self.destination = p["destination"]
            self.parent = target.recordName
            self.fields["List"] = reference(self.parent)
            self.manual_order(self.source, add=False)
            self.manual_order(target, add=True)
        for key, name in (("title", "TitleDocument"), ("notes", "NotesDocument")):
            if key in p:
                value = RemindersWriteAPI._text_document_for_update(
                    self.record.fields if self.record else None, name, p[key])
                if value is not None:
                    self.fields[name] = field("STRING", value)
        if "completed" in p:
            self.fields["CompletionDate"] = field("TIMESTAMP", self.now if p["completed"] else None)
        for key in ("completed", "flagged", "priority"):
            if key in p:
                self.fields[key.capitalize()] = field("INT64", int(p[key]))
        if ("repeat" in p or "dueDate" in p or "time" in p) and p.get("repeat", self.row.get("repeat")):
            require(p.get("dueDate", self.row.get("dueDate")), "date")
            if p.get("repeat", self.row.get("repeat")).startswith("FREQ=HOURLY"):
                require(p.get("time", self.row.get("time")), "date")
        if "repeat" in p:
            self.repeat(p["repeat"])
        if "tags" in p:
            self.tags(p["tags"])
        if "url" in p or "image" in p:
            self.attachments()
        if "dueDate" in p or "location" in p:
            self.alarms()
        if p.get("urgent", self.row.get("urgent")):
            require(p.get("time", self.row.get("time")), "date")
        if "urgent" in p:
            require(self.snapshot.person and self.row.get("canUrgent", True), "person")

    def repeat(self, value):
        require(not self.row.get("completed") and not self.patch.get("completed"), "readonly")
        if self.row.get("recurring"):
            prior, rules = self.snapshot.repeat_rule(self.item)
            require(prior and len(rules) == 1, "complex")
            current = rules[0]
            changes = wc_rules.fields(value) if value else {"Deleted": field("INT64", 1)}
            resolution(current, changes)
            self.ops.append(operation(current.recordName, changes, current))
            if not value:
                self.fields["RecurrenceRuleIDs"] = field("STRING_LIST", [])
        else:
            require(value, "input")
            uid = new_id()
            values = dict(Reminder=reference(self.name), FirstDayOfTheWeek=field("INT64", 0),
                          Imported=field("INT64", 0), Deleted=field("INT64", 0), **wc_rules.fields(value))
            self.ops.append(operation("RecurrenceRule/" + uid, values, parent=self.name))
            self.fields["RecurrenceRuleIDs"] = field("STRING_LIST", [uid])

    def tags(self, names):
        require(self.row.get("canTags", True), "complex")
        old = self.snapshot.linked(self.item.hashtag_ids, "Hashtag", self.name) if self.item else []
        by_name = {self.snapshot.service._mapper.record_to_hashtag(r).name: r for r in old}
        require(len(by_name) == len(old), "complex")
        ids = []
        for name in names:
            if name in by_name:
                ids.append(_as_raw_id(by_name.pop(name).recordName, "Hashtag"))
                continue
            uid = new_id()
            ids.append(uid)
            fields = {"Name": field("STRING", name, True), "Type": field("INT64", 0),
                      "Reminder": reference(self.name), "Imported": field("INT64", 0),
                      "CreationDate": field("TIMESTAMP", self.now), "Deleted": field("INT64", 0)}
            self.ops.append(operation("Hashtag/" + uid, fields))
        for r in by_name.values():
            self.ops.append(operation(r.recordName, {"Deleted": field("INT64", 1)}, r))
        self.fields["HashtagIDs"] = field("STRING_LIST", ids)

    def attachments(self):
        ids = list(self.item.attachment_ids) if self.item else []
        if "url" in self.patch:
            require(self.row.get("canUrl", True), "complex")
            old = next((r for r in self.snapshot.linked(ids, "Attachment", self.name)
                        if r.fields.get_value("Type") == "URL"), None)
            url = self.patch["url"]
            if old and not url:
                self.ops.append(operation(old.recordName, {"Deleted": field("INT64", 1)}, old))
                ids.remove(_as_raw_id(old.recordName, "Attachment"))
            elif url:
                fields = {"URL": field("STRING", url, True), "Type": field("STRING", "URL")}
                if old:
                    self.ops.append(operation(old.recordName, fields, old))
                else:
                    uid = new_id()
                    ids.append(uid)
                    fields.update(UTI=field("STRING", "public.url"), Reminder=reference(self.name),
                                  Imported=field("INT64", 0), Deleted=field("INT64", 0))
                    self.ops.append(operation("Attachment/" + uid, fields, parent=self.name))
        if "image" in self.patch:
            self.image_id = new_id()
            ids.append(self.image_id)
        self.fields["AttachmentIDs"] = field("STRING_LIST", ids)

    def alarms(self):
        pairs = self.snapshot.alarms(self.item) if self.item else []
        ids = list(self.item.alarm_ids) if self.item else []
        revised = {}
        if "dueDate" in self.patch:
            require(self.row.get("canSchedule", True) and self.row.get("urgent", False) is not None, "complex")
            when, all_day = schedule(self.patch["dueDate"], self.patch["time"])
            timestamp = int(when.timestamp() * 1000) if when else None
            self.fields.update(AllDay=field("INT64", int(all_day)), DueDate=field("TIMESTAMP", timestamp),
                               TimeZone=field("STRING", get_localzone_name() if when and not all_day else None))
            if self.item and self.item.start_date:
                self.fields["StartDate"] = field("TIMESTAMP", timestamp)
            revised["Date"] = date_trigger(when) if when and not all_day else None
        if "location" in self.patch:
            require(self.row.get("canLocation", True), "complex")
            loc = self.patch["location"]
            revised["Location"] = location_trigger(loc) if loc else None
        for kind, fields in revised.items():
            previous = [(a, t) for a, t in pairs if t.fields.get_value("Type") == kind]
            require(len(previous) <= 1, "complex")
            if previous:
                a, t = previous[0]
                if fields:
                    if kind == "Date":
                        self.date_alarm = (a.recordName, a, {"AcknowledgedDate": field("TIMESTAMP", None)})
                    self.ops.append(operation(t.recordName, fields, t))
                else:
                    for r in (a, t):
                        self.ops.append(operation(r.recordName, {"Deleted": field("INT64", 1)}, r))
                    ids.remove(_as_raw_id(a.recordName, "Alarm"))
            elif fields:
                aid, tid = new_id(), new_id()
                name = "Alarm/" + aid
                ids.append(aid)
                alarm = dict(AlarmUID=field("STRING", aid), TriggerID=field("STRING", tid),
                             Imported=field("INT64", 0), Deleted=field("INT64", 0), Reminder=reference(self.name))
                fields.update(Imported=field("INT64", 0), Deleted=field("INT64", 0), Alarm=reference(name))
                if kind == "Date":
                    self.date_alarm = (name, None, alarm)
                else:
                    self.ops.append(operation(name, alarm, parent=self.name))
                self.ops.append(operation("AlarmTrigger/" + tid, fields, parent=name))
        if ids or self.item and self.item.alarm_ids:
            self.fields["AlarmIDs"] = field("STRING_LIST", ids)

    def upload(self, name, column, data):
        result = self.snapshot.service._raw.upload_asset(
            record_type=name.split("/")[0], field_name=column, record_name=name,
            data=data, zone_id=_REMINDERS_ZONE_REQ)
        return field("ASSETID", result.model_dump(mode="json", exclude_none=True))

    def prepare_assets(self):
        if self.section_data:
            source = self.source.recordName
            # Update the asset pointer and its revision in the same list operation
            # as any manual-order changes. Apple devices merge using the checksum token.
            fields = self.list_changes.setdefault(source, {})
            fields[ASSET] = self.upload(source, ASSET, self.section_data)
            fields[CHECKSUM] = field("STRING", hashlib.sha512(self.section_data).hexdigest(), True)
        if "image" in self.patch:
            image = self.patch["image"]
            data = base64.b64decode(image["data"], validate=True)
            require(0 < len(data) <= 8 * 1024 * 1024 and data.startswith(b"\xff\xd8\xff") and
                    data.endswith(b"\xff\xd9") and
                    all(type(image[k]) is int and 0 < image[k] <= 8192 for k in ("width", "height")), "image")
            name = "Attachment/" + self.image_id
            fields = dict(Type=field("STRING", "Image"), UTI=field("STRING", "public.jpeg"),
                          Reminder=reference(self.name), FileName=field("STRING", "image.jpg", True),
                          Imported=field("INT64", 0), Deleted=field("INT64", 0),
                          Width=field("INT64", image["width"]), Height=field("INT64", image["height"]),
                          FileSize=field("INT64", len(data)), FileAsset=self.upload(name, "FileAsset", data))
            self.ops.append(operation(name, fields, parent=self.name))
        if "urgent" in self.patch:
            raw = _encode_urgent_presentation_alarms(enabled=self.patch["urgent"], person_id=self.snapshot.person)
            self.fields["UrgentPresentationAlarmsAsData"] = self.upload(self.name, "UrgentPresentationAlarmsAsData", raw)
            self.fields["UrgentPresentationAlarmsChecksum"] = field("STRING", hashlib.sha512(raw).hexdigest(), True)

    def operations(self):
        # Save the parent before records that reference it. CloudKit otherwise
        # treats a later explicit parent update as a duplicate in this batch.
        parents = []
        for name, values in self.list_changes.items():
            current = self.snapshot.records[name]
            resolution(current, values, ["reminderIDsMergeableOrdering"] if "ReminderIDs" in values else [])
            parents.append(operation(name, values, current))
        if self.section_only:
            require(self.section_data and self.source.recordName in self.list_changes, "sections")
            return [*parents, *self.ops]
        require(bool(self.fields or self.ops), "input")
        self.fields["LastModifiedDate"] = field("TIMESTAMP", self.now)
        resolution(self.record, self.fields, ["alarmStorage"] if "AlarmIDs" in self.fields else [])
        if self.date_alarm:
            name, current, values = self.date_alarm
            # Link this trigger to the exact due-date revision; a reschedule must also
            # clear the previous acknowledgement, otherwise the device can skip it.
            token = json.loads(self.fields["ResolutionTokenMap"]["value"])["map"]["dueDate"]
            nonce = token["counter"] * 100_000_000_000 + token["modificationTime"]
            values["DueDateResolutionTokenAsNonce"] = field("DOUBLE", nonce)
            self.ops.insert(0, operation(name, values, current, self.name if not current else None))
        return [*parents, operation(self.name, self.fields, self.record, self.parent), *self.ops]

    def matches(self, snapshot):
        row = snapshot.rows.get(self.key)
        source = self.source.recordName
        if self.section_data:
            if snapshot.documents.get(source) is None or snapshot.memberships.get((source, self.name)) != self.section_id:
                return False
        if self.mode == "delete":
            return row is None
        if not row or row["sourceId"] != self.destination:
            return False
        if self.section_only:
            if row["sectionId"] != self.section_id:
                return False
            name = (self.patch["section"] or {}).get("name")
            return not name or snapshot.sections[source][self.section_id].fields.get_value("DisplayName") == name.strip()
        if "time" in self.patch:
            dates = [(a, t) for a, t in snapshot.alarms(snapshot.items[self.key]) if t.fields.get_value("Type") == "Date"]
            if self.patch["time"]:
                if len(dates) != 1:
                    return False
                alarm, trigger = dates[0]
                due, _ = schedule(self.patch["dueDate"], self.patch["time"])
                expected = json.loads(base64.b64decode(date_trigger(due)["DateComponentsData"]["value"]))
                if (json.loads(trigger.fields.get_value("DateComponentsData")) != expected or
                        alarm.fields.get_value("DueDateResolutionTokenAsNonce") !=
                        self.date_alarm[2]["DueDateResolutionTokenAsNonce"]["value"]):
                    return False
            elif dates:
                return False
        for k, v in self.patch.items():
            if k == "destination":
                continue
            if k == "image":
                if row["imageCount"] != self.row.get("imageCount", 0) + 1:
                    return False
                continue
            actual = row[k]
            if k == "repeat":
                if bool(v) != row["recurring"] or (v and (not actual or wc_rules.parts(actual) != wc_rules.parts(v))):
                    return False
                continue
            if k == "time" and actual:
                actual = datetime.fromisoformat(actual).strftime("%H:%M")
            if k == "tags":
                actual, v = sorted(actual), sorted(v)
            if actual != v:
                return False
        if self.item:
            for k in ("title", "notes", "dueDate", "time", "flagged", "completed", "urgent", "priority",
                      "url", "tags", "location", "parentId", "repeat", "recurring"):
                if k == "recurring" and "repeat" in self.patch:
                    continue
                if k not in self.patch and self.row.get(k) != row.get(k):
                    return False
        return True


class ListChange:
    """Manage a private list or create an empty section without manufacturing a reminder."""
    def __init__(self, snapshot, request):
        self.mode = request["action"]
        source = request["sourceId"]
        self.ops, self.removed = [], set()
        patch = request.get("patch") or {}
        require(isinstance(patch, dict) and not request.get("parentId") and not request.get("id"))
        if self.mode != "deleteList":
            require(set(patch) == {"name"} and isinstance(patch["name"], str))
            self.title = patch["name"].strip()
            require(0 < len(self.title) <= 64 and all(ord(c) >= 32 for c in self.title))
        if self.mode in ("createList", "createSection"):
            identifier = UUID(request["requestId"])
            require(identifier.version == 4)
            self.name = ("List/" if self.mode == "createList" else "ListSection/") + str(identifier).upper()
            require(self.name not in snapshot.records, "conflict")
        if self.mode == "createList":
            require(source == snapshot.account and not request.get("version"), "target")
            require(not any((r.fields.get_value("Name") or "").casefold() == self.title.casefold()
                            for r in snapshot.lists.values()), "conflict")
            self.key = snapshot.key(self.name)
            values = dict(Imported=field("INT64", 0), Deleted=field("INT64", 0),
                          IsLinkedToAccount=field("INT64", 1), IsGroup=field("INT64", 0),
                          Name=field("STRING", self.title, True), ReminderIDs=field("STRING", "[]"),
                          ShouldAutoCategorizeItems=field("INT64", 0, True),
                          ShouldCategorizeGroceryItems=field("INT64", 0, True))
            color = next((r.fields.get_value("Color") for r in snapshot.lists.values()
                          if r.fields.get_value("Color")), None)
            if color:
                values["Color"] = field("STRING", color)
            resolution(None, values, ["parentAccount", "reminderIDsMergeableOrdering"])
            self.ops.append(operation(self.name, values))
            return
        current = snapshot.lists.get(source)
        require(current and current.recordChangeTag and snapshot.list_version(current) == request.get("version"), "conflict")
        self.source = current.recordName
        self.key = source
        if self.mode == "createSection":
            require(snapshot.documents[self.source] is not None, "sections")
            require(not any((s.fields.get_value("DisplayName") or "").casefold() == self.title.casefold()
                            for s in snapshot.sections[self.source].values()), "conflict")
            self.key = snapshot.key(self.name)
            values = dict(CreationDate=field("TIMESTAMP", int(clock.time() * 1000)), Imported=field("INT64", 0),
                          Deleted=field("INT64", 0), DisplayName=field("STRING", self.title, True),
                          List=reference(self.source))
            resolution(None, values, ["minimumSupportedVersion"])
            self.ops.append(operation(self.name, values, parent=self.source))
        elif self.mode == "renameList":
            require(not any((r.fields.get_value("Name") or "").casefold() == self.title.casefold()
                            for k, r in snapshot.lists.items() if k != source), "conflict")
            values = {"Name": field("STRING", self.title, True)}
            resolution(current, values)
            self.ops.append(operation(current.recordName, values, current))
        else:
            require(self.mode == "deleteList" and not patch)
            require(len(snapshot.lists) > 1 and not current.fields.get_value("IsDefault"), "lastList")
            members = snapshot.list_members(current)
            require(len(members) < 200 and snapshot.documents[self.source] is not None, "limit")
            require(all((not r.parent or r.parent.recordName == self.source or
                         r.parent.recordName in {m.recordName for m in members}) and
                        r.fields.get_value("List").recordName == self.source for r in members), "complex")
            # Tombstone only the exact private list, its reminders and sections in one conditional modify.
            for record in [current, *members]:
                values = {"Deleted": field("INT64", 1)}
                if record.recordType == "Reminder":
                    values["LastModifiedDate"] = field("TIMESTAMP", int(clock.time() * 1000))
                resolution(record, values)
                self.ops.append(operation(record.recordName, values, record))
                self.removed.add(record.recordName)

    def matches(self, snapshot):
        if self.mode == "deleteList":
            return not self.removed.intersection(snapshot.records)
        if self.mode == "createSection":
            section = snapshot.sections.get(self.source, {}).get(self.key)
            return section is not None and section.fields.get_value("DisplayName") == self.title
        found = snapshot.lists.get(self.key)
        return found is not None and found.fields.get_value("Name") == self.title


def commit(api, snapshot, request):
    catalog = request["action"] in ("createList", "renameList", "deleteList", "createSection")
    change = ListChange(snapshot, request) if catalog else Change(snapshot, request)
    session = api.session
    session.write = True
    try:
        if catalog:
            ops = change.ops
        else:
            session.uploading = True
            try:
                change.prepare_assets()
            finally:
                session.uploading = False
            ops = change.operations()
        response = snapshot.service._raw.modify(operations=ops, zone_id=_REMINDERS_ZONE_REQ, atomic=True)
        verified = {r.recordName for r in response.records if isinstance(r, CKRecord) and r.recordChangeTag}
        require(verified == {op.record.recordName for op in ops}, "uncertain")
    finally:
        session.write = False
    # Re-read the same private zone, including linked alarm and attachment records.
    latest = CloudSnapshot(snapshot.service, snapshot.account, snapshot.cache)
    require(change.matches(latest), "uncertain")
    if request.get("parentId"):
        require(latest.rows[change.key]["parentId"] == request["parentId"], "uncertain")
    return latest, change.key
