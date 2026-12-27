"""Opt-in private Notes. Only the selected note is decoded. All service IDs stay in the worker."""
import base64
from contextlib import contextmanager
import json
from unittest.mock import patch
from urllib.parse import urlsplit

from pyicloud.common.cloudkit import CKErrorItem, CKRecord, CKTombstoneRecord, CKZoneChangesZoneReq
from pyicloud.services.notes._constants import NOTES_ZONE
from pyicloud.services.notes.encoding import validate_plain_document
from pyicloud.services.notes.exceptions import (
    NoteLockedError, NoteNotFound, NoteRevisionConflict, NotesApiError, NotesAuthError, NotesError,
    NotesRateLimited, NotesWriteUncertain, NotesZoneNotFoundError,
)
from wc_session import Failure, NOTES_DB, allowed, dpapi
from wc_read import opaque

TRASH = "TrashFolder-CloudKit"
DEFAULT = "DefaultFolder-CloudKit"
WRITES = {"create", "update", "move", "trash", "restore"}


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


def read_detail(service, name, handles):
    # Check the same record that the SDK decodes, including read-only rich documents.
    lookup = service._lookup_note_record
    private = False

    def capture(*args, **kwargs):
        nonlocal private
        record = lookup(*args, **kwargs)
        private = record.recordName == name and service._is_private_record(record)
        return record

    with patch.object(service, "_lookup_note_record", capture):
        note = service.get(name, with_attachments=False)
    require(note.id == name, "identity")
    return note, dict(detail(service, note, handles), isPrivate=private)


def body_text(note):
    text = note.text
    require(isinstance(text, str) and len(text) <= 1000000, "complex")
    header = (note.title or "") + "\n"
    # A Notes title is a paragraph in the stored document as well as metadata.
    if text.startswith(header):
        return text[len(header):].removeprefix("\n").removesuffix("\n")
    return "" if text == note.title else text


def detail(service, note, handles):
    require(not note.is_locked, "lockedNote")
    result = summary(note, handles)
    result.update(body=body_text(note), editable=False, version=None)
    tag = note.record_change_tag
    if tag and note.title and len(note.title) <= 512 and len(result["body"]) <= 250000:
        try:
            # The pinned SDK checks the entire folder chain, attachments and unsupported history.
            record, source = service._require_write_note(note.id, tag)
            raw = record.fields.get_value("TextDataEncrypted")
            if isinstance(raw, bytes) and source == note.folder_id:
                plain = validate_plain_document(raw)
                if plain.document.note.note_text == note.text:
                    result.update(editable=True, version=opaque("revision", handles.account, note.id, tag))
        except (ValueError, NotesError):
            pass
    return result


@contextmanager
def one_write(service, session):
    # pyicloud 2026.12.4 sends mutations directly via its pinned adapter, bypassing Session.send.
    # Check the prepared URL and mark submission at that boundary. There is never a redirect or retry.
    client = service.raw._client._http
    send = client._send_mutation_once

    def checked(adapter, request, settings):
        require(not session.sent, "replay")
        require(urlsplit(request.url).path == NOTES_DB + "records/modify" and
                allowed(request.method, request.url, session.region, root=session.root, write=True, notes=True),
                "blocked")
        settings["verify"] = True
        session.sent = True
        return send(adapter, request, settings)

    with patch.object(client, "_send_mutation_once", checked):
        yield
    require(session.sent, "uncertain")


def execute(service, session, handles, query):
    action = query["action"]
    if action == "browse":
        return catalog(service, handles)
    require(action in WRITES or action == "open")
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
        original, current = read_detail(service, name, handles)
        if action == "open":
            return dict(selected=current)
        require(current["editable"], "readonly")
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
        elif action == "update":
            ack = service.update_note(name, title=title, text=body, expected_change_tag=tag)
        elif action == "trash":
            ack = service.trash_note(name, expected_change_tag=tag)
        else:
            move = service.restore_note if action == "restore" else service.move_note
            ack = move(name, folder_id=folder, expected_change_tag=tag)
    require(action == "create" or (ack.id == name and ack.record_change_tag != tag), "uncertain")
    confirmed, result = read_detail(service, ack.id, handles)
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
