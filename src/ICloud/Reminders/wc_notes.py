"""Opt-in private Notes. Only the selected note is decoded. All service IDs stay in the worker."""
import base64
from contextlib import contextmanager
import json
import time
from unittest.mock import patch
from urllib.parse import urlsplit

from pyicloud.common.cloudkit import CKErrorItem, CKRecord, CKTombstoneRecord, CKZoneChangesZoneReq
from pyicloud.services.notes._constants import NOTES_ZONE
from pyicloud.services.notes.encoding import encode_note_edit, inline_note_objects, validate_plain_document, validate_rich_document
from pyicloud.services.notes.models.write import NotesWriteField
from pyicloud.services.notes.service import _PLAIN_NOTE_FIELDS
from pyicloud.services.notes.exceptions import (
    NoteLockedError, NoteNotFound, NoteRevisionConflict, NotesApiError, NotesAuthError, NotesError,
    NotesRateLimited, NotesWriteUncertain, NotesZoneNotFoundError,
)
from wc_session import Failure, NOTES_DB, allowed, dpapi
from wc_read import opaque
import wc_native_note as native

TRASH = "TrashFolder-CloudKit"
DEFAULT = "DefaultFolder-CloudKit"
WRITES = {"create", "update", "move", "trash", "restore", "createFolder"}


def require(ok, error="input"):
    if not ok:
        raise Failure(error)


class Handles:
    """An in-memory, user-protected lookup table for one account's browser window."""
    def __init__(self, region, account, payload=None):
        self.region, self.account, self.names = region, account, {}
        if payload:
            try:
                raw = dpapi(region, base64.b64decode(payload, validate=True), decrypt=True)
                kind, owner, names = json.loads(raw)
                require(kind == "note-locators-v1" and owner == account and isinstance(names, dict), "identity")
                self.names = names
            except (TypeError, ValueError, KeyError):
                raise Failure("target") from None

    def add(self, kind, name):
        require(isinstance(name, str) and 0 < len(name) <= 512, "incomplete")
        key = opaque(kind, self.account, name)
        self.names[key] = name
        return key

    def find(self, kind, key):
        name = self.names.get(key)
        require(name and opaque(kind, self.account, name) == key, "target")
        return name

    def seal(self):
        raw = json.dumps(["note-locators-v1", self.account, self.names], separators=(",", ":")).encode()
        require(len(raw) < 510 * 1024, "limit")
        return base64.b64encode(dpapi(self.region, raw)).decode("ascii")


def summary(note, handles, tag=None):
    locked = note.is_locked
    tag = tag or getattr(note, "record_change_tag", None)
    return dict(id=handles.add("locked" if locked else "note", note.id),
                folder=handles.add("folder", note.folder_id) if note.folder_id else None,
                title="" if locked else (note.title or ""), snippet="" if locked else (note.snippet or "")[:300],
                modified=note.modified_at.isoformat() if note.modified_at else None,
                revision=opaque("revision", handles.account, note.id, tag) if tag and not locked else None,
                locked=locked, trash=note.folder_id == TRASH)


def catalog(service, handles):
    folders = {}
    for rec in changes(service, ["Folder"], ["TitleEncrypted", "ParentFolder"], False):
        if isinstance(rec, CKTombstoneRecord) or rec.deleted:
            folders.pop(rec.recordName, None)
        elif isinstance(rec, CKRecord) and rec.recordType == "Folder":
            name = service._decode_encrypted(rec.fields.get_value("TitleEncrypted"))
            parent = getattr(rec.fields.get_value("ParentFolder"), "recordName", None)
            key = handles.add("folder", rec.recordName)
            folders[rec.recordName] = dict(id=key, name=name or ("最近删除" if rec.recordName == TRASH else "备忘录"),
                                           isDefault=rec.recordName == DEFAULT, isPrivate=service._is_private_record(rec),
                                           parent=handles.add("folder", parent) if parent else None,
                                           trash=rec.recordName == TRASH)
            require(len(folders) <= 1000, "limit")
    # Fetch metadata, never TextDataEncrypted or attachment fields in this call.
    rows = {}
    for rec in changes(service, ["Note", "PasswordProtectedNote"],
                       ["TitleEncrypted", "SnippetEncrypted", "ModificationDate", "Deleted", "Folder"], True):
        if isinstance(rec, CKTombstoneRecord) or rec.deleted:
            rows.pop(rec.recordName, None)
        elif isinstance(rec, CKRecord) and rec.recordType in ("Note", "PasswordProtectedNote"):
            row = service._summary_from_record(rec)
            if row.is_deleted and row.folder_id != TRASH:
                rows.pop(row.id, None)
            else:
                rows[row.id] = dict(summary(row, handles, rec.recordChangeTag),
                                    isPrivate=service._is_private_record(rec))
            require(len(rows) <= 4000, "limit")
    # A pin belongs to the account, not the content revision. Read this tiny
    # index in the same metadata pass, never one lookup per note.
    pins = {}
    for rec in changes(service, ["Note_UserSpecific"], ["Note", "IsPinned"], False):
        if isinstance(rec, CKTombstoneRecord) or rec.deleted:
            pins.pop(rec.recordName, None)
        elif isinstance(rec, CKRecord) and rec.recordType == "Note_UserSpecific" and service._is_private_record(rec):
            target = getattr(rec.fields.get_value("Note"), "recordName", None)
            if rec.fields.get_value("IsPinned") == 1 and target in rows:
                pins[rec.recordName] = target
            else:
                pins.pop(rec.recordName, None)
            require(len(pins) <= 4000, "limit")
    for name in pins.values():
        if not rows[name]["trash"] and rows[name]["isPrivate"]:
            rows[name]["pinned"] = True
    return dict(folders=list(folders.values()), rows=list(rows.values()))


def changes(service, types, keys, reverse):
    req = CKZoneChangesZoneReq(zoneID=NOTES_ZONE, desiredRecordTypes=types, desiredKeys=keys, reverse=reverse)
    tokens = set()
    for page in service.raw.changes(zone_req=req):
        if page.moreComing:
            require(page.syncToken and page.syncToken not in tokens and len(tokens) < 1000, "pagination")
            tokens.add(page.syncToken)
        for rec in page.records:
            require(not isinstance(rec, CKErrorItem), "cloud")
            yield rec


def read_detail(service, name, handles, extended=None):
    # Check the same record that the SDK decodes, including read-only rich documents.
    lookup = service._lookup_note_record
    snapshot = None

    def capture(*args, **kwargs):
        nonlocal snapshot
        # Use the very same record for decoding, revision and shape checks.
        snapshot = lookup(*args, desired_keys=None, require_single=True)
        return snapshot

    with patch.object(service, "_lookup_note_record", capture):
        note = service.get(name, with_attachments=False)
    require(note.id == name, "identity")
    private = snapshot is not None and snapshot.recordName == name and service._is_private_record(snapshot)
    return note, dict(detail(service, note, handles, extended, snapshot), isPrivate=private)


def body_text(note):
    text = note.text
    require(isinstance(text, str) and len(text) <= 1000000, "complex")
    header = (note.title or "") + "\n"
    # A Notes title is a paragraph in the stored document as well as metadata.
    if text.startswith(header):
        return text[len(header):].removeprefix("\n").removesuffix("\n")
    return "" if text == note.title else text


def detail(service, note, handles, extended=None, snapshot=None):
    require(not note.is_locked, "lockedNote")
    result = summary(note, handles)
    result.update(body=body_text(note), editable=False, version=None)
    tag = note.record_change_tag
    if not tag:
        return result
    # Moving a record doesn't require flattening its document. Use the same
    # privacy, revision, ancestry and linked-object checks as the SDK's move.
    try:
        if native.applies(snapshot):
            device = native.inspect(service, snapshot, note)
            result.update(movable=True, version=result["revision"], editable=device.editable)
            if device.editable:
                result["body"] = device.body
            if extended is not None:
                extended.append(device)
            return result
        record, source = service._require_write_note(note.id, tag, existing_image=None)
        raw = record.fields.get_value("TextDataEncrypted")
        if not isinstance(raw, bytes) or source != note.folder_id:
            return result
        links = inline_note_objects(raw)
        result.update(movable=True, version=opaque("revision", handles.account, note.id, tag))
        if not note.title or len(note.title) > 512 or len(result["body"]) > 250000:
            return result
        try:
            parsed = validate_plain_document(raw)
        except ValueError:
            # Only patch the precise changed body range. Never round-trip rich
            # paragraphs, lists or checkboxes through a plain text encoder.
            parsed = validate_rich_document(raw)
            if parsed.document.note.note_text == note.text and result["body"]:
                result.update(editable=True, inlineEdit=True)
        else:
            if parsed.document.note.note_text == note.text and not links:
                # Some plain Apple notes retain replica or paper metadata rejected by
                # update_note. Keep the SDK's validated record and preserve those fields.
                if isinstance(record, CKRecord) and set(record.fields.keys()) - _PLAIN_NOTE_FIELDS:
                    if record.fields.get_value("FirstAttachmentThumbnail") is not None:
                        return result
                    if extended is not None:
                        extended.append(record)
                result.update(editable=True)
    except (ValueError, NotesError):
        pass
    return result


def update_extended(service, record, folder, title, body):
    # record is the private, revision-checked snapshot validated by detail().
    fields = service._preserved_write_fields(record, folder)
    edit = encode_note_edit(record.fields.get_value("TextDataEncrypted"), title, body)
    for key, value in (("TextDataEncrypted", edit.body), ("SnippetEncrypted", edit.snippet),
                       ("TitleEncrypted", edit.title), ("ModificationDate", time.time_ns() // 1_000_000)):
        fields[key] = NotesWriteField(value=value)
    return service._submit_note_update(record, folder, fields)


def text_change(before, after):
    """Choose one unambiguous fragment, including context for insert/delete."""
    require(before and before != after, "complex")
    left, end = 0, min(len(before), len(after))
    while left < end and before[left] == after[left]:
        left += 1
    right = 0
    while right < end - left and before[-1 - right] == after[-1 - right]:
        right += 1
    for radius in (0, 1, 2, 4, 8, 16, 32, 64, 128, 256):
        start = max(0, left - radius)
        suffix = max(0, right - radius)
        old = before[start:len(before) - suffix]
        new = after[start:len(after) - suffix]
        if old and new and before.find(old) == start and before.find(old, start + 1) < 0:
            return old, new
    raise Failure("complex")


@contextmanager
def one_write(service, session, media=()):
    # pyicloud 2026.12.4 sends mutations directly via its pinned adapter, bypassing Session.send.
    # Check the prepared URL and mark submission at that boundary. There is never a redirect or retry.
    client = service.raw._client._http
    send = client._send_mutation_once
    reservations = set(media)

    def checked(adapter, request, settings):
        require(not session.sent, "replay")
        path = urlsplit(request.url).path
        asset = path == NOTES_DB + "assets/upload"
        require((asset or path == NOTES_DB + "records/modify") and
                allowed(request.method, request.url, session.region, root=session.root, write=True,
                        notes=True, note_asset=asset), "blocked")
        settings["verify"] = True
        if asset:
            data = json.loads(request.body)
            item, = data["tokens"]
            key = item["recordName"]
            require(key in reservations and item == dict(recordType="Media", fieldName="Asset", recordName=key)
                    and data.get("zoneID") == dict(zoneName="Notes"), "blocked")
            reservations.remove(key)
        else:
            require(not reservations, "blocked")
            session.sent = True
        return send(adapter, request, settings)

    with patch.object(client, "_send_mutation_once", checked):
        yield
    require(session.sent, "uncertain")


def execute(service, session, handles, query):
    action = query["action"]
    if action == "browse":
        return catalog(service, handles)
    require(action in WRITES or action in ("open", "asset"))
    if action == "asset" or query.get("structured") and action != "createFolder":
        from wc_structured_notes import execute as structured
        return structured(service, session, handles, query, summary, one_write)
    require(not query.get("paper"), "input")
    if action == "createFolder":
        label = query.get("title")
        require(isinstance(label, str) and 0 < len(label) <= 64 and label.strip() == label and
                label.splitlines() == [label] and not any(ord(c) < 32 for c in label))
        with one_write(service, session):
            ack = service.create_folder(label)
        try:
            result = catalog(service, handles)
        except Exception:
            raise Failure("uncertain") from None
        key = handles.add("folder", ack.id)
        require(any(f["id"] == key and f["name"] == label and f["isPrivate"] and
                    not f["trash"] and not f["parent"] for f in result["folders"]), "uncertain")
        return dict(result, createdFolder=key)
    folder = None
    if action in ("move", "restore", "create"):
        folder = handles.find("folder", query.get("folder"))
        require(folder != TRASH, "target")
    title, body = query.get("title"), query.get("body")
    if action in ("create", "update"):
        require(isinstance(title, str) and title.strip() and len(title) <= 512 and title.splitlines() == [title] and
                isinstance(body, str) and len(body) <= 250000 and "\r" not in body and "\0" not in title + body)
    if action != "create":
        name = handles.find("note", query.get("id"))
        extended = []
        original, current = read_detail(service, name, handles, extended)
        if action == "open":
            return dict(selected=current)
        require(current["editable"] if action == "update" else current.get("movable"), "readonly")
        require(current["version"] == query.get("version"), "conflict")
        require(current["trash"] == (action == "restore"), "target")
        tag = original.record_change_tag
        if action == "move":
            require(original.folder_id != folder, "target")
        if action == "update":
            folder = original.folder_id
        if action == "trash":
            folder = TRASH
    with one_write(service, session):
        if action == "create":
            ack = service.create_note(title, body, folder_id=folder)
        elif extended and isinstance(extended[0], native.NativeNote):
            ack = native.submit(service, extended[0], folder, action, title, body)
        elif action == "update" and current.get("inlineEdit"):
            require(title == current["title"], "complex")
            old, new = text_change(current["body"], body.removesuffix("\n"))
            ack = service.replace_note_text(name, old=old, new=new, expected_change_tag=tag)
        elif action == "update" and extended:
            ack = update_extended(service, extended[0], folder, title, body)
        elif action == "update":
            ack = service.update_note(name, title=title, text=body, expected_change_tag=tag)
        elif action == "trash":
            ack = service.trash_note(name, expected_change_tag=tag)
        else:
            move = service.restore_note if action == "restore" else service.move_note
            ack = move(name, folder_id=folder, expected_change_tag=tag)
    require(action == "create" or (ack.id == name and ack.record_change_tag != tag), "uncertain")
    try:
        confirmed, result = read_detail(service, ack.id, handles)
    except Exception:
        raise Failure("uncertain") from None
    require(confirmed.id == ack.id and ack.record_change_tag and confirmed.record_change_tag == ack.record_change_tag and
            confirmed.folder_id == folder and confirmed.is_deleted == (action == "trash"), "uncertain")
    if action in ("update", "create"):
        require(result["title"] == title and result["body"] == body.removesuffix("\n"), "uncertain")
    else:
        require(confirmed.title == original.title and confirmed.text == original.text, "uncertain")
    return dict(selected=result)


def dispatch(api, region, account, query):
    service = api.notes
    api.session.root = service.service_root.rstrip("/")
    api.session.notes = True
    handles = Handles(region, account, None if query["action"] == "browse" else query.get("handle"))
    try:
        response = execute(service, api.session, handles, query)
    except (NoteRevisionConflict, NoteNotFound):
        raise Failure("conflict") from None
    except NoteLockedError:
        raise Failure("lockedNote") from None
    except NotesWriteUncertain:
        raise Failure("uncertain") from None
    except NotesZoneNotFoundError:
        raise Failure("notesUnavailable") from None
    except NotesAuthError:
        raise Failure("consent") from None
    except NotesRateLimited:
        raise Failure("rate") from None
    except NotesApiError:
        raise Failure("cloud") from None
    except (ValueError, NotesError):
        raise Failure("complex") from None
    return dict(handle=handles.seal(), **response)
