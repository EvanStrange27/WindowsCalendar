"""Private Notes attachments. Only follow references in the verified, selected document."""
import base64
import gzip
from pathlib import PureWindowsPath
import re
from uuid import uuid4

from pyicloud.common.cloudkit import CKAssetToken, CKRecord
from pyicloud.services.notes import table_encoding as tables
from pyicloud.services.notes._constants import NOTES_ZONE_NAME
from pyicloud.services.notes.encoding import TABLE_UTI
from pyicloud.services.notes.protobuf import notes_pb2 as pb
import requests

import wc_note_document as document
from wc_note_document import need
from wc_read import opaque
from wc_session import Failure, asset_url

MAX_BYTES = 8 * 1024 * 1024
MAX_DOWNLOAD = 20 * 1024 * 1024
ZONE = dict(zoneName=NOTES_ZONE_NAME)
IMAGES = {"public.png", "public.jpeg", "public.tiff", "public.image", "com.compuserve.gif",
          "public.heic", "public.heif", "org.webmproject.webp", "com.microsoft.bmp"}
TYPES = {".pdf": "com.adobe.pdf", ".txt": "public.plain-text", ".rtf": "public.rtf",
         ".csv": "public.comma-separated-values-text", ".zip": "public.zip-archive",
         ".docx": "org.openxmlformats.wordprocessingml.document",
         ".xlsx": "org.openxmlformats.spreadsheetml.sheet", ".mp3": "public.mp3",
         ".mp4": "public.mpeg-4", ".mov": "com.apple.quicktime-movie", ".m4a": "com.apple.m4a-audio"}


def b64(data):
    return base64.b64encode(data if isinstance(data, bytes) else data.encode("utf-8")).decode("ascii")


def ref(name):
    return dict(recordName=name, action="VALIDATE", zoneID=ZONE)


def operation(kind, name, parent, fields, tag=None):
    record = dict(recordType=kind, recordName=name, parent=dict(recordName=parent),
                  fields={k: dict(value=v) for k, v in fields.items()})
    if tag:
        record["recordChangeTag"] = tag
    elif kind == "Note":
        record["createShortGUID"] = True
    return dict(operationType="update" if tag else "create", record=record)


def download(asset, budget=MAX_DOWNLOAD):
    need(isinstance(asset, CKAssetToken) and 0 < (asset.size or 0) <= budget, "limit")
    data = asset.downloadedData
    if data is None:
        need(isinstance(asset.downloadURL, str), "incomplete")
        with requests.get(asset_url(asset.downloadURL), timeout=(6, 18), stream=True, allow_redirects=False) as res:
            need(res.status_code == 200, "network")
            data = res.raw.read(asset.size + 1, decode_content=True)
    need(isinstance(data, bytes) and len(data) == asset.size, "incomplete")
    return data


def _linked(service, name, keys, types):
    records = {}
    keys = list(dict.fromkeys(keys))
    for start in range(0, len(keys), 40):
        ids = keys[start:start+40]
        for child in service.raw.lookup(ids).records:
            if (not isinstance(child, CKRecord) or child.recordName not in ids or child.recordType not in types
                    or not child.recordChangeTag or not service._is_private_record(child) or child.deleted
                    or child.fields.get_value("Deleted") or not child.parent or child.parent.recordName != name):
                continue
            if child.recordType != "Media" and getattr(child.fields.get_value("Note"), "recordName", None) != name:
                continue
            records[child.recordName] = child
    return records


def _preview(child, original, image, budget):
    previews = child.fields.get_value("PreviewImages") or []
    options = [child.fields.get_value("FallbackImage"), *previews]
    if image and isinstance(original, CKAssetToken):
        # iPhones may store HEIC or TIFF originals. Prefer the supplied preview
        # for these and always leave the original accessible for download.
        native = child.fields.get_value("UTI") in ("public.png", "public.jpeg", "com.compuserve.gif")
        if native and 0 < (original.size or 0) <= 2 * 1024 * 1024:
            options.insert(0, original)
        else:
            options.append(original)
    for asset in options:
        if isinstance(asset, CKAssetToken) and 0 < (asset.size or 0) <= budget:
            try:
                data = download(asset, budget)
                if data.startswith((b"\x89PNG\r\n\x1a\n", b"\xff\xd8\xff", b"GIF87a", b"GIF89a")):
                    return data
            except (Failure, requests.RequestException, OSError, ValueError):
                continue
    return None


def inspect(service, page, name, owner, previews):
    children = _linked(service, name, [info.attachment_identifier for info in page.links.values()],
                       {"Attachment", "InlineAttachment"})
    media_keys = {k: getattr(v.fields.get_value("Media"), "recordName", None) for k, v in children.items()}
    media = _linked(service, name, [key for key in media_keys.values() if key], {"Media"})
    objects = []
    budget = MAX_BYTES if previews else 0
    for key, info in page.links.items():
        ident = info.attachment_identifier
        child = children.get(ident)
        file = media.get(media_keys.get(ident))
        obj = dict(key=key, kind="preview", name="附件",
                   version=opaque("note-child", owner, name, ident, getattr(child, "recordChangeTag", None),
                                  getattr(file, "recordChangeTag", None)))
        objects.append(obj)
        if not child:
            obj["name"] = "附件暂不可用"
            continue
        f = child.fields.get_value
        uti = info.type_uti
        if uti == TABLE_UTI:
            obj["name"] = "表格"
            raw = f("MergeableDataEncrypted")
            if (not isinstance(raw, bytes) or f("UTIEncrypted") != TABLE_UTI.encode() or
                    any(f(k) is not None for k in ("MergeableDataAsset", "EncryptedValues", "EncryptedValuesAsset"))):
                raw = None
            if raw:
                try:
                    obj.update(table_view(raw))
                    page.children[key] = (child, raw)
                    continue
                except (ValueError, IndexError, Failure):
                    obj["name"] = "表格（仅预览）"
        elif uti == "com.apple.paper":
            obj["name"] = "手写内容"
        else:
            title = service._decode_encrypted(f("TitleEncrypted"))
            if title:
                obj["name"] = title[:256]
        original = file.fields.get_value("Asset") if file else None
        if isinstance(original, CKAssetToken):
            filename = service._decode_encrypted(file.fields.get_value("FilenameEncrypted"))
            obj.update(kind="image" if uti in IMAGES else "file", size=original.size or 0,
                       name=PureWindowsPath(filename).name[:256] if filename else obj["name"])
            page.children[key] = (child, original)
        if budget > 0:
            data = _preview(child, original, uti in IMAGES, budget)
            if data:
                obj.update(preview=b64(data))
                budget -= len(data)
    return objects


def _validate_cells(rows):
    need(isinstance(rows, list) and 1 <= len(rows) <= 32 and
         all(isinstance(r, list) and len(r) == len(rows[0]) and 1 <= len(r) <= 32 for r in rows) and
         all(isinstance(v, str) for r in rows for v in r) and
         sum(tables._validate_cell_text(v) for r in rows for v in r) <= 65536, "input")


def _resize(raw, rows, cols):
    grid = tables.table_cells(raw)
    for axis, old, new in (("row", len(grid), rows), ("column", len(grid[0]), cols)):
        while old != new:
            add = old < new
            raw = base64.b64decode(tables.encode_table_resize(
                raw, axis=axis, action="insert" if add else "delete", index=old + int(add), confirm_nonempty=True))
            old += 1 if add else -1
    return raw


def _cell_parts(cell):
    text = cell.note_text.encode("utf-16-le")
    pos = 0
    for run in cell.attribute_run:
        end = pos + 2 * run.length
        need(pos < end <= len(text) and not run.HasField("attachment_info"), "objectRange")
        yield text[pos:end].decode("utf-16-le"), run
        pos = end
    need(pos == len(text), "objectRange")


def _cell_appearance(cell):
    result = []
    for text, run in _cell_parts(cell):
        attrs = document.appearance(run)
        p = run.paragraph_style
        if p.HasField("style_type") and p.style_type in (0, 1, 2):
            attrs["marks"] |= 1
        result.append(dict(text=text, **attrs))
    return [] if all(set(r) == {"text", "marks"} and not r["marks"] for r in result) else result


def _check_cell(cell, clocks):
    # The SDK checks linear history, clock coverage and marker positions for
    # bare cells. Check styles separately, without clearing them on the source.
    list(_cell_parts(cell))
    history = pb.Note()
    history.CopyFrom(cell)
    for run in history.attribute_run:
        run.CopyFrom(pb.AttributeRun(length=run.length))
    tables._replace_cell_history(history, clocks)


def table_view(raw):
    data = tables._load_table(raw).mergable_data_object.mergeable_data_object_data
    grid = tables._TableGraph(data).grid()
    rows = [[cell.note_text for cell in row] for row in grid]
    _validate_cells(rows)
    result = dict(kind="table", cells=rows)
    try:
        styles = [[_cell_appearance(cell) for cell in row] for row in grid]
        if any(any(row) for row in styles):
            result["cellStyles"] = styles
        clocks = tables._table_text_clocks(data)
        need(not any(n.HasField("timestamp") for n in tables._table_text_nodes(data)))
        for row in grid:
            for cell in row:
                _check_cell(cell, clocks)
    except (Failure, ValueError, OverflowError):
        result["readOnly"] = True
    return result


def _cell_runs(cell, value):
    """Keep the native span of each surviving character. New characters inherit their neighbour."""
    original = [run for text, run in _cell_parts(cell) for _ in text]
    previous, runs = None, []
    first = original[0] if original else pb.AttributeRun()
    for ch, index in zip(value, document._origins(cell.note_text, value), strict=True):
        source = original[index] if index is not None else (previous if previous is not None else first)
        if source is not previous:
            run = pb.AttributeRun()
            run.CopyFrom(source)
            run.length = 0
            runs.append(run)
            previous = source
        runs[-1].length += document._units(ch)
    return runs


def table_edit(raw, rows, actor=None):
    _validate_cells(rows)
    compressed = raw.startswith(document.GZIP)
    raw = _resize(raw, len(rows), len(rows[0]))
    proto = tables._load_table(raw)
    data = proto.mergable_data_object.mergeable_data_object_data
    grid = tables._TableGraph(data).grid()
    clocks = tables._table_text_clocks(data)
    changed, count = [], 0
    for i, row in enumerate(rows):
        for j, value in enumerate(row):
            cell = grid[i][j]
            if cell.note_text == value:
                continue
            _check_cell(cell, clocks)
            edits = document.deltas(cell.note_text, value)
            count += sum(length for _, _, length in edits)
            changed.append((cell, value, edits))
    if changed:
        actor = actor or uuid4().bytes
        nodes = tables._table_text_nodes(data)
        need(not any(node.HasField("timestamp") for node in nodes))
        marker, clock = document.reserve(data.text_timestamp, nodes, actor, count)
        if actor not in data.mergeable_data_object_uuid_item:
            data.mergeable_data_object_uuid_item.append(actor)
        clocks = tables._table_text_clocks(data)
        for cell, value, edits in changed:
            runs = _cell_runs(cell, value)
            clock = document.splice(cell, edits, marker, clock)
            cell.note_text = value
            del cell.attribute_run[:]
            cell.attribute_run.extend(runs)
            _check_cell(cell, clocks)
    need(proto.ByteSize() <= document.LIMIT, "limit")
    result = (gzip.compress(proto.SerializeToString(), mtime=0) if compressed
              else base64.b64decode(tables._encode_table(proto)))
    need(tables.table_cells(result) == tuple(map(tuple, rows)))
    return b64(result)


def _file(obj):
    filename = obj.get("name")
    need(isinstance(filename, str) and 0 < len(filename) <= 255 and
         filename == PureWindowsPath(filename).name and not re.search(r'[\\/:*?"<>|\x00-\x1f]', filename), "input")
    data = base64.b64decode(obj["data"], validate=True)
    need(0 < len(data) <= MAX_BYTES, "limit")
    if obj["kind"] == "image":
        if data.startswith(b"\x89PNG\r\n\x1a\n"):
            uti = "public.png"
        elif data.startswith(b"\xff\xd8\xff"):
            uti = "public.jpeg"
        elif data.startswith((b"GIF87a", b"GIF89a")):
            uti = "com.compuserve.gif"
        else:
            raise Failure("image")
        need(all(type(obj.get(k)) is int and 0 < obj[k] <= 32768 for k in ("width", "height")), "image")
    else:
        need(obj["kind"] == "file", "input")
        uti = TYPES.get(PureWindowsPath(filename).suffix.lower(), "public.data")
    return uti, data


def prepare(page, old, name, objects, now, actor=None):
    """Build one guarded change set. Existing IDs always come from the selected document."""
    links, ops, uploads = {}, [], {}
    by_key = {o["key"]: o for o in old}
    total = 0
    for obj in objects:
        key, kind = obj["key"], obj["kind"]
        if key in page.links:
            original = by_key[key]
            need(kind == original["kind"] and obj.get("version") == original["version"], "conflict")
            links[key] = page.links[key]
            if kind == "table" and obj.get("cells") != original["cells"]:
                need(not original.get("readOnly"), "readonly")
                record, raw = page.children[key]
                fields = dict(MergeableDataEncrypted=table_edit(raw, obj["cells"], actor), LastModificationDate=now)
                ops.append(operation("Attachment", record.recordName, name, fields, record.recordChangeTag))
            continue
        need(not obj.get("version"), "conflict")
        identifier = str(uuid4())
        fields = dict(Note=ref(name), CreationDate=now, MinimumSupportedNotesVersion=2)
        if kind == "table":
            uti = TABLE_UTI
            _validate_cells(obj["cells"])
            fields.update(TitleEncrypted=b64("Table"), MergeableDataEncrypted=tables.encode_new_table(obj["cells"]))
        else:
            uti, data = _file(obj)
            total += len(data)
            need(total <= MAX_BYTES, "limit")
            media = str(uuid4())
            uploads[media] = data
            ops.append(operation("Media", media, name, dict(FilenameEncrypted=b64(obj["name"]), Deleted=0,
                                                           MinimumSupportedNotesVersion=2)))
            fields.update(Media=ref(media), FileSize=len(data), LastModificationDate=now, Deleted=0)
            if kind == "image":
                fields.update(Width=float(obj["width"]), Height=float(obj["height"]), Orientation=1)
        fields.update(UTI=uti, UTIEncrypted=b64(uti))
        ops.append(operation("Attachment", identifier, name, fields))
        links[key] = pb.AttachmentInfo(attachment_identifier=identifier, type_uti=uti)
    need(len(ops) <= 100, "limit")
    return links, ops, uploads
