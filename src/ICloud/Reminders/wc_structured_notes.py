"""Desktop Notes round trip. The public text automation path stays independent of binary data."""
import base64
import time
from uuid import uuid4

from pyicloud.common.cloudkit import CKRecord
from pyicloud.common.cloudkit.models import CKReference
from pyicloud.services.notes.service import _IMAGE_NOTE_FIELDS
import requests

import wc_note_document as document
from wc_note_document import need
import wc_note_objects as objects
from wc_note_objects import b64, operation, ref, ZONE
from wc_session import Failure, asset_url

TRASH = "TrashFolder-CloudKit"


def _movable(service, record, note):
    f = record.fields.get_value
    folder = f("Folder")
    if (not record.recordChangeTag or not record.recordChangeTag.strip() or record.recordType != "Note" or
            record.deleted or f("Deleted") or not service._is_private_record(record) or
            not isinstance(folder, CKReference) or not folder.recordName or folder.recordName != note.folder_id or
            f("Folders") != [folder] or folder.zoneID and folder.zoneID.zoneName != ZONE["zoneName"] or
            record.parent and record.parent.recordName != folder.recordName):
        return False
    service._verify_note_source_folder(folder.recordName)
    return True


def _read(service, handles, name, summary, *, previews=False, structure=True):
    record = service._lookup_note_record(name, desired_keys=None, require_single=True)
    need(isinstance(record, CKRecord) and record.recordName == name and not record.deleted, "identity")
    need(record.recordType == "Note", "lockedNote")
    note = service._summary_from_record(record)
    need(not note.is_locked and note.id == name, "lockedNote")
    private = service._is_private_record(record)
    row = summary(note, handles, record.recordChangeTag)
    row.update(body="", editable=False, isPrivate=private)
    if not private:
        row.update(issue="shared")
        return record, row, None
    if _movable(service, record, note):
        row.update(movable=True, version=row["revision"])
    f = record.fields.get_value
    raw = f("TextDataEncrypted")
    if f("TextDataAsset") is not None:
        row.update(issue="external")
        if structure and not isinstance(raw, bytes):
            raw = objects.download(f("TextDataAsset"), document.LIMIT)
    if not isinstance(raw, bytes):
        row.update(issue="external")
        return record, row, None
    try:
        page = document.read(raw, handles.account, name, row["title"])
    except (ValueError, Failure, OverflowError) as ex:
        row["issue"] = "objectRange" if isinstance(ex, Failure) and str(ex) == "objectRange" else "history"
        row["body"], page = document.preview(raw, handles.account, name, row["title"])
        if page is None:
            return record, row, None
    body = document.content(page.lines)
    row["body"] = body
    if structure:
        children = objects.inspect(service, page, name, handles.account, previews)
        row.update(paper=dict(lines=page.lines, objects=children))
    if not row.get("movable") or not set(record.fields) <= _IMAGE_NOTE_FIELDS:
        row.update(issue="metadata")
    elif len(row["title"]) > 512 or len(page.proto.document.note.note_text.encode("utf-8")) > 65536:
        row.update(issue="size")
    elif not row.get("issue"):
        row.update(editable=True)
    return record, row, page


def _upload(client, name, data):
    result = client.raw_post("/assets/upload", dict(zoneID=ZONE, tokens=[
        dict(recordType="Media", fieldName="Asset", recordName=name)
    ]), allow_redirects=False, require_no_retry=True)
    token, = result["tokens"]
    need(isinstance(token.get("url"), str), "incomplete")
    # Use a new request, never the signed-in session, for the one-time content URL.
    # Notes requires the upload receipt, which the SDK's generic asset projection drops.
    with requests.post(asset_url(token["url"]), data=data, timeout=(10, 40), allow_redirects=False,
                       headers={"Content-Type": "application/octet-stream"}) as res:
        need(res.status_code == 200, "cloud")
        receipt = res.json()["singleFile"]
    need(isinstance(receipt, dict) and receipt.get("size") == len(data) and
         all(receipt.get(k) for k in ("fileChecksum", "referenceChecksum", "wrappingKey", "receipt")), "incomplete")
    return {k: receipt[k] for k in ("fileChecksum", "referenceChecksum", "wrappingKey", "size", "receipt")}


def _send(service, session, once, ops, uploads):
    client = service.raw._client
    with once(service, session, uploads):
        for op in ops:
            r = op["record"]
            if r["recordType"] == "Media":
                r["fields"]["Asset"] = dict(value=_upload(client, r["recordName"], uploads[r["recordName"]]))
        data = client.raw_post("/records/modify", dict(operations=ops, zoneID=ZONE, atomic=True),
                               allow_redirects=False, require_no_retry=True)
    # A partial response cannot authorize retrying the same change.
    result = data.get("records") if isinstance(data, dict) else None
    need(isinstance(result, list) and len(result) == len(ops), "uncertain")
    by_name = {item.get("recordName"): item for item in result if isinstance(item, dict)}
    versions = {}
    for op in ops:
        r = op["record"]
        item = by_name.get(r["recordName"])
        need(item and "serverErrorCode" not in item and item.get("recordType") == r["recordType"] and
             not item.get("deleted") and item.get("recordChangeTag") and
             item["recordChangeTag"] != r.get("recordChangeTag") and
             item.get("zoneID", ZONE).get("zoneName") == ZONE["zoneName"], "uncertain")
        versions[r["recordName"]] = item["recordChangeTag"]
    return versions


def _same(row, page, lines, links, items, versions):
    need(page and row.get("paper") and len(page.links) == len(links), "uncertain")
    # Confirm the actual server-assigned links in document order, including previously attached files.
    keys = dict(zip(links, page.links))
    for sent, saved in keys.items():
        need(links[sent] == page.links[saved], "uncertain")
    for line in lines:
        for run in line["runs"]:
            if "piece" in run:
                run["piece"] = keys[run["piece"]]
    need(lines == page.lines and len(row["paper"]["objects"]) == len(items), "uncertain")
    for old, new in zip(items, row["paper"]["objects"]):
        need(new["key"] == keys[old["key"]] and new["kind"] == old["kind"], "uncertain")
        if new["kind"] == "table":
            need(new["cells"] == old["cells"], "uncertain")
        elif old.get("data"):
            need(new["name"] == old["name"] and new["size"] == len(base64.b64decode(old["data"])), "uncertain")
        child = page.children.get(new["key"])
        if child and child[0].recordName in versions:
            need(child[0].recordChangeTag == versions[child[0].recordName], "uncertain")
        elif old.get("version"):
            need(new["version"] == old["version"], "uncertain")


def execute(service, session, handles, query, summary, once):
    action = query["action"]
    previews = not query.get("skipPreviews", False)
    creating = action == "create"
    text = creating or action == "update"
    name = str(uuid4()) if creating else handles.find("note", query.get("id"))
    tag = None
    if not creating:
        record, row, page = _read(service, handles, name, summary, previews=previews and action == "open",
                                  structure=action in ("open", "update", "asset"))
        if action == "open":
            return dict(selected=row)
        need(row["revision"] and row["revision"] == query.get("version"), "conflict")
        if action == "asset":
            key = query.get("piece")
            need(page and key in page.children, "target")
            info = next(o for o in row["paper"]["objects"] if o["key"] == key)
            need(info["version"] == query.get("pieceVersion") and info["kind"] in ("image", "file"), "conflict")
            return dict(asset=b64(objects.download(page.children[key][1])))
        need(row["editable"] if text else row.get("movable"), "readonly")
        need(row["trash"] == (action == "restore"), "target")
        tag = record.recordChangeTag
    if action in ("create", "move", "restore"):
        folder = handles.find("folder", query.get("folder"))
        need(folder != TRASH and (creating or record.fields.get_value("Folder").recordName != folder), "target")
        service._verify_private_folder_chain(folder)
    elif action == "trash":
        folder = TRASH
        service._verify_note_source_folder(folder)
    else:
        need(action == "update", "input")
        folder = record.fields.get_value("Folder").recordName

    now = time.time_ns() // 1_000_000
    fields, children, uploads = {}, [], {}
    if creating or not text:
        fields.update(Folder=ref(folder), Folders=[ref(folder)], FoldersModificationDate=now)
    if text:
        title, body = query.get("title"), query.get("body")
        need(isinstance(title, str) and title.strip() and len(title) <= 512 and title.splitlines() == [title] and
             isinstance(body, str) and len(body) <= 250000 and isinstance(query.get("paper"), dict), "input")
        if creating:
            page = document.empty(title)
            fields["CreationDate"] = now
        lines, items = document.normalize(query["paper"], body)
        actor = document.local_actor(query.get("replica"), name)
        originals = [] if creating else row["paper"]["objects"]
        items = objects.resolve_previews(items, originals)
        links, children, uploads = objects.prepare(page, originals, name, items, now, actor)
        encoded = document.encode(page, title, lines, links, creating, actor)
        snippet = " ".join(body.replace(document.OBJECT, " ").split())[:200] or (items[0]["kind"] if items else "")
        fields.update(TitleEncrypted=b64(title), SnippetEncrypted=b64(snippet), TextDataEncrypted=b64(encoded),
                      ModificationDate=now)
        old_first, new_first = next(iter(page.links), None), next(iter(links), None)
        if old_first != new_first:
            fields["FirstAttachmentUTIEncrypted"] = b64(links[new_first].type_uti) if new_first else None
            if old_first:
                fields["FirstAttachmentThumbnail"] = None
        if links and (creating or not record.fields.get_value("MinimumSupportedNotesVersion")):
            fields["MinimumSupportedNotesVersion"] = 2
    elif action == "restore":
        fields["ModificationDate"] = now

    versions = _send(service, session, once, [operation("Note", name, folder, fields, tag), *children], uploads)
    try:
        check, result, saved = _read(service, handles, name, summary, previews=previews and text)
        need(check.recordChangeTag == versions[name] and result["folder"] == handles.add("folder", folder) and
             result["trash"] == (action == "trash"), "uncertain")
        if text:
            need(result["body"] == body and result["title"] == title and
                 check.fields.get_value("TextDataEncrypted") == encoded, "uncertain")
            _same(result, saved, lines, links, items, versions)
        else:
            need(result["title"] == row["title"] and check.fields.get_value("TextDataEncrypted") ==
                 record.fields.get_value("TextDataEncrypted"), "uncertain")
        return dict(selected=result)
    except Exception:
        raise Failure("uncertain") from None
