"""Project private CloudKit or legacy reminders. Never return service IDs or asset URLs."""
import concurrent.futures
from datetime import datetime
import hashlib
import json
import requests
from urllib3.exceptions import HTTPError
from tzlocal import get_localzone, get_localzone_name

from pyicloud.common.cloudkit import CKErrorItem, CKRecord, CKTombstoneRecord
from pyicloud.services.reminders._protocol import _as_record_name, _ref_name
from wc_session import Failure, asset_url
from wc_sections import read_document

TYPES = ["List", "ListSection", "Reminder", "Alarm", "AlarmTrigger", "Hashtag", "Attachment", "RecurrenceRule"]
MAX_RECORDS = 50000


def opaque(*values):
    return hashlib.sha256(json.dumps(values, separators=(",", ":")).encode()).hexdigest()[:32]


def instant(value):
    return value.astimezone(get_localzone()).isoformat() if value else None


def private_records(service):
    records, seen = {}, set()
    for page in service._reads._iter_zone_change_pages(desired_record_types=TYPES, results_limit=200):
        if len(seen) >= 1000 or (page.moreComing and (not page.syncToken or page.syncToken in seen)):
            raise Failure("pagination")
        seen.add(page.syncToken)
        for rec in page.records:
            if isinstance(rec, CKErrorItem):
                raise Failure("cloud")
            if isinstance(rec, CKTombstoneRecord):
                records.pop(rec.recordName, None)
            elif isinstance(rec, CKRecord) and rec.recordType in TYPES:
                if rec.deleted or rec.fields.get_value("Deleted"):
                    records.pop(rec.recordName, None)
                else:
                    records[rec.recordName] = rec
            if len(records) > MAX_RECORDS:
                raise Failure("limit")
    if not seen:
        raise Failure("incomplete")
    return records


def load_urgent(asset):
    """Use a clean HTTPS request, without iCloud cookies. The signed URL authorizes just this asset."""
    if not asset or (asset.size or 0) > 65536:
        return None
    try:
        data = asset.downloadedData
        if data is None:
            with requests.get(asset_url(asset.downloadURL), timeout=(6, 12), stream=True,
                              allow_redirects=False) as response:
                if response.status_code != 200:
                    return None
                data = response.raw.read(65537, decode_content=True)
        if len(data) > 65536:
            return None
        entries = json.loads(data)["account"]
        if not isinstance(entries, list) or len(entries) != 1:
            return None
        enabled, person = entries[0]["isEnabled"], entries[0]["personID"]
        if type(enabled) is bool and isinstance(person, str) and 0 < len(person) <= 256:
            return [enabled, person]
    except (ValueError, KeyError, TypeError, AttributeError, OSError, Failure, requests.RequestException, HTTPError):
        pass
    return None


def urgent_states(records, cache):
    # A checksum is a cache key, never evidence that an alarm is enabled.
    flags, missing, next_cache = {}, {}, {}
    for key, record in records.items():
        if record.recordType != "Reminder":
            continue
        checksum = record.fields.get_value("UrgentPresentationAlarmsChecksum")
        asset = record.fields.get_value("UrgentPresentationAlarmsAsData")
        if not checksum and not asset:
            flags[key] = [False, None]
            continue
        token = opaque(key, checksum, getattr(asset, "fileChecksum", None))
        if checksum and token in cache:
            flags[key] = next_cache[token] = cache[token]
        else:
            missing[key] = (token if checksum else None, asset)
    if missing:
        with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
            for key, info in zip(missing, pool.map(load_urgent, (m[1] for m in missing.values()))):
                flags[key] = info or [None, None]
                if info and missing[key][0]:
                    next_cache[missing[key][0]] = info
    persons = {person for _, person in flags.values() if person}
    return (flags, next(iter(persons)) if len(persons) == 1 else None,
            dict(list(next_cache.items())[-1024:]))


def list_visible(record):
    f = record.fields
    # Do not opt a shared/group item into a personal-account write.
    return not (f.get_value("IsGroup") or f.get_value("IsSmartList") or f.get_value("IsShared")
                or f.get_value("Share") or getattr(record, "share", None)
                or getattr(record, "shareReference", None))


def due_values(item):
    if not item.due_date:
        return None, None
    if item.all_day:
        return item.due_date.date().isoformat(), None
    local = get_localzone()
    wall = (item.due_date.astimezone(local) if item.time_zone else
            item.due_date.replace(tzinfo=local))
    return wall.date().isoformat(), wall.isoformat()


def value_of_ref(record, field):
    return _ref_name(record.fields, field)


class CloudSnapshot:
    def __init__(self, service, account, cache):
        self.service, self.account = service, account
        self.records = private_records(service)
        self.lists = {self.key(k): r for k, r in self.records.items()
                      if r.recordType == "List" and list_visible(r)}
        allowed = {r.recordName for r in self.lists.values()}
        self.sections = {k: {} for k in allowed}
        for rec in self.records.values():
            if rec.recordType != "ListSection":
                continue
            source = value_of_ref(rec, "List")
            if source in allowed and (not rec.parent or rec.parent.recordName == source):
                self.sections[source][self.key(rec.recordName)] = rec
        self.documents = {l.recordName: read_document(l) for l in self.lists.values()}
        self.memberships = {}
        for source, document in self.documents.items():
            if document is not None:
                for member in document["memberships"]:
                    if member.get("groupID"):
                        self.memberships[source, "Reminder/" + member["memberID"].upper()] = (
                            self.key("ListSection/" + member["groupID"].upper()))
        candidates = {k: r for k, r in self.records.items()
                      if r.recordType == "Reminder" and value_of_ref(r, "List") in allowed}
        self.flags, self.person, self.cache = urgent_states(candidates, cache)
        self.items = {self.key(k): service._mapper.record_to_reminder(r, download_assets=False)
                      for k, r in candidates.items()}
        self.children = {}
        self.by_list = {k: list(self.sections[k].values()) for k in allowed}
        for key, t in self.items.items():
            self.by_list[t.list_id].append(self.records[t.id])
            if t.parent_reminder_id:
                self.children.setdefault(t.parent_reminder_id, []).append(key)
        self.rows = {k: self.row(k, t) for k, t in self.items.items()}

    def key(self, value):
        return opaque("cloudkit", self.account, value)

    def linked(self, ids, kind, parent, relation="Reminder"):
        result = []
        for rid in ids:
            rec = self.records.get(_as_record_name(rid, kind))
            if rec and rec.recordType == kind and value_of_ref(rec, relation) == parent:
                result.append(rec)
        return result

    def alarms(self, item):
        pairs = []
        for alarm in self.linked(item.alarm_ids, "Alarm", item.id):
            trigger_id = alarm.fields.get_value("TriggerID")
            triggers = self.linked([trigger_id], "AlarmTrigger", alarm.recordName, "Alarm") if trigger_id else []
            if triggers:
                pairs.append((alarm, triggers[0]))
        return pairs

    def simple_repeat(self, item):
        rules = self.linked(item.recurrence_rule_ids, "RecurrenceRule", item.id)
        if not item.recurrence_rule_ids:
            return 0, rules
        if len(rules) == len(item.recurrence_rule_ids) == 1 and rules[0].recordChangeTag:
            rule = rules[0]
            selectors = {"DaysOfTheWeek", "DaysOfTheMonth", "MonthsOfTheYear", "WeeksOfTheYear",
                         "DaysOfTheYear", "SetPositions"}
            known = selectors | {"Reminder", "Frequency", "Interval", "OccurrenceCount", "FirstDayOfTheWeek",
                                 "Imported", "Deleted", "ResolutionTokenMap", "CreationDate", "LastModifiedDate"}
            if not set(rule.fields) - known and (not rule.parent or rule.parent.recordName == item.id):
                try:
                    parsed = self.service._mapper.record_to_recurrence_rule(rule)
                except (ValueError, TypeError, KeyError):
                    return None, rules
                if (not parsed.frequency_invalid and parsed.interval == 1 and parsed.occurrence_count == 0 and
                        not any((parsed.days_of_the_week, parsed.days_of_the_month, parsed.months_of_the_year,
                                 parsed.weeks_of_the_year, parsed.days_of_the_year, parsed.set_positions))):
                    return int(parsed.frequency) + 1, rules
        return None, rules

    def row(self, key, item):
        due, at = due_values(item)
        flags = self.flags[item.id]
        tags = self.linked(item.hashtag_ids, "Hashtag", item.id)
        attachments = self.linked(item.attachment_ids, "Attachment", item.id)
        urls = [self.service._mapper.record_to_attachment(a).url for a in attachments
                if a.fields.get_value("Type") == "URL"]
        images = [a for a in attachments if a.fields.get_value("Type") == "Image"]
        tag_names = [self.service._mapper.record_to_hashtag(t).name for t in tags]
        alarms = self.alarms(item)
        kinds = [t.fields.get_value("Type") for _, t in alarms]
        locations = [self.service._mapper.record_to_alarm_trigger(t) for _, t in alarms
                     if t.fields.get_value("Type") == "Location"]
        location = None
        if len(locations) == 1:
            loc = locations[0]
            location = {"name": loc.title or loc.address, "lat": loc.latitude, "lon": loc.longitude,
                        "radius": loc.radius, "leaving": int(loc.proximity) == 2}
        repeat, rules = self.simple_repeat(item)
        linked = tags + rules + attachments + [record for pair in alarms for record in pair]
        section_id = self.memberships.get((item.list_id, item.id))
        section = self.sections[item.list_id].get(section_id)
        version = opaque(item.record_change_tag, section_id, section.recordChangeTag if section else None,
                         self.documents[item.list_id] is not None, sorted((r.recordName, r.recordChangeTag) for r in linked),
                         sorted(self.children.get(item.id, [])))
        # Complex records stay readable. Opaque alarm/attachment payloads are never rewritten.
        simple = (item.record_change_tag and not item.undecodable_text_fields and
                  repeat is not None and not self.records[item.id].fields.get_value("AssignmentIDs"))
        schedule_safe = (len(alarms) == len(item.alarm_ids) and kinds.count("Date") <= 1 and
                         not item.early_reminders and (not item.start_date or item.start_date == item.due_date))
        return dict(id=key, sourceId=self.key(item.list_id), title=item.title or "无标题",
                    sectionId=section_id if section else None,
                    canSection=self.documents[item.list_id] is not None and not item.parent_reminder_id and
                    (not section_id or section is not None),
                    notes=item.desc, version=version, createdAt=instant(item.created), completed=item.completed,
                    dueDate=due, time=at, priority=item.priority, flagged=item.flagged, urgent=flags[0],
                    tags=tag_names, parentId=self.key(item.parent_reminder_id) if item.parent_reminder_id else None,
                    url=urls[0] if urls else "", imageCount=len(images), location=location,
                    messaging=any(kind in ("Messaging", "Message", "Communication") for kind in kinds),
                    editable=bool(simple), canSchedule=bool(schedule_safe), canUrgent=bool(self.person and flags[0] is not None),
                    canTags=len(tags) == len(item.hashtag_ids), canUrl=len(urls) <= 1 and len(attachments) == len(item.attachment_ids),
                    canLocation=len(locations) <= 1 and len(alarms) == len(item.alarm_ids),
                    repeat=repeat, recurring=bool(item.recurrence_rule_ids), hasChildren=bool(self.children.get(item.id)))

    def list_members(self, record):
        return self.by_list[record.recordName]

    def list_version(self, record):
        return opaque(self.account, record.recordName, record.recordChangeTag,
                      sorted((r.recordName, r.recordChangeTag) for r in self.list_members(record)))

    def data(self):
        lists = [dict(id=k, version=self.list_version(r), name=str(r.fields.get_value("Name") or "未命名"),
                      color=r.fields.get_value("Color"), writable=bool(r.recordChangeTag),
                      sections=[dict(id=s, name=v.fields.get_value("DisplayName") or "未命名分区",
                                     version=opaque(v.recordChangeTag))
                                for s, v in self.sections[r.recordName].items()],
                      sectionsLoaded=self.documents[r.recordName] is not None)
                 for k, r in self.lists.items()]
        return dict(backend="cloudkit", lists=lists, tasks=list(self.rows.values()),
                    canUrgent=bool(self.person))


def legacy_date(values, all_day=False):
    if not isinstance(values, list) or len(values) < 4:
        return None
    try:
        # [date key, year, month, day, hour, minute, minutes since midnight].
        # A full-day entry may also include a nonzero local offset.
        parts = [int(v) for v in values[1:4 if all_day else 6]]
        if len(parts) < 3:
            return None
        value = datetime(*parts, tzinfo=get_localzone())
        return value.date().isoformat() if all_day else value.isoformat()
    except (ValueError, TypeError, OverflowError):
        return None


def legacy_data(data, account):
    if not isinstance(data.get("Collections"), list) or not isinstance(data.get("Reminders"), list):
        raise Failure("legacy")
    def key(value):
        return opaque("legacy", account, value)
    lists = {v["guid"]: dict(id=key(v["guid"]), name=v.get("title") or "未命名",
                             color=v.get("color"), writable=False)
             for v in data["Collections"] if v.get("guid") and not v.get("deleted")
             and not v.get("isFamily") and not v.get("shared")}
    tasks = []
    for r in data["Reminders"]:
        if r.get("deleted") or not r.get("guid") or r.get("pGuid") not in lists:
            continue
        when = legacy_date(r.get("dueDate"), r.get("dueDateIsAllDay", False))
        tasks.append(dict(id=key(r["guid"]), sourceId=key(r["pGuid"]), title=r.get("title") or "无标题",
                          notes=r.get("description") or r.get("notes") or "",
                          completed=bool(r.get("completed") or r.get("completedDate")),
                          dueDate=when[:10] if when else None, time=when if when and "T" in when else None,
                          createdAt=legacy_date(r.get("createdDate")), priority=int(r.get("priority") or 0),
                          flagged=r.get("flagged") if isinstance(r.get("flagged"), bool) else None,
                          urgent=None, version=opaque(r.get("etag"), r.get("lastModifiedDate")),
                          editable=False, tags=[], url=""))
    return dict(backend="legacy", lists=list(lists.values()), tasks=tasks, canUrgent=False)


def read_legacy(api, account):
    # The absence of one zone is not permission to try another region or service.
    if any(not z.deleted and z.zoneID.zoneName == "Reminders" for z in api.reminders._raw.zones_list().zones):
        raise Failure("incomplete")
    if not (api.webservices or {}).get("reminders"):
        raise Failure("zone")
    root = api.get_webservice_url("reminders").rstrip("/")
    api.session.legacy = root
    try:
        params = {**api.params, "clientVersion": "4.0", "lang": "zh-cn", "usertz": get_localzone_name()}
        response = api.session.get(root + "/rd/startup", params=params, allow_redirects=False)
        if response.status_code != 200:
            raise Failure("legacy")
        return legacy_data(response.json(), account)
    finally:
        api.session.legacy = None
