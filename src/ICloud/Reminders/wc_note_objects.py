"""Private Notes attachments. Only follow references in the verified, selected document."""
import base64
import gzip
from pathlib import PureWindowsPath
import re
from uuid import uuid4
import zlib

from google.protobuf.message import DecodeError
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


def _load_table(raw):
    # Some phones explicitly serialize an empty, length-delimited field 2 on
    # the data container. Keep it on the original. No other unknown field,
    # nested extension or nonempty value is covered by this compatibility case.
    try:
        return tables._load_table(raw)
    except ValueError:
        if not raw.startswith(document.GZIP) or len(raw) > document.LIMIT:
            raise
    try:
        stream = zlib.decompressobj(31)
        decoded = stream.decompress(raw, document.LIMIT + 1)
        need(stream.eof and not stream.unused_data and len(decoded) <= document.LIMIT)
        proto = pb.MergableDataProto.FromString(decoded)
    except (zlib.error, DecodeError):
        raise ValueError from None
    known = pb.MergableDataProto()
    known.CopyFrom(proto)
    known.DiscardUnknownFields()
    wrapper = known.mergable_data_object
    need(not known.serialization_version and not wrapper.serialization_version and not wrapper.version)
    wrapper.mergeable_data_object_data.MergeFromString(b"\x12\x00")
    need(known == proto)
    return proto


def _new_table(rows):
    proto = tables._load_table(base64.b64decode(tables.encode_new_table(rows)))
    data = proto.mergable_data_object.mergeable_data_object_data
    # The SDK starts both marker sequences at zero but only counts cell
    # text. Reserve the marker range even when every cell is initially empty.
    offset = max(len(rows), len(rows[0]))
    data.text_timestamp.clock[0].replica_clock[0].clock += offset
    for entry in data.mergeable_data_object_entry:
        if entry.HasField("note"):
            for span in entry.note.substring[1:-1]:
                span.char_id.clock += offset
    return tables._encode_table(proto)


def _check_grid(data, grid):
    clocks = tables._table_text_clocks(data)
    need(not any(n.HasField("timestamp") for n in tables._table_text_nodes(data)))
    for row in grid:
        for cell in row:
            _check_cell(cell, clocks)
    graph = tables._TableGraph(data)
    refs = graph.root_references()
    need(refs["crRows"] != refs["crColumns"])
    for key in ("crRows", "crColumns"):
        axis, _ = tables._checked_axis(graph, refs[key])
        markers = axis.ordering.array.contents
        # Older desktop tables may have been saved empty. Only cover the
        # original SDK marker span, after checking every cell with the original
        # clocks. The creator can move to a different slot after a cell edit.
        count = len(markers.note_text)
        if len(markers.substring) == 3:
            span = markers.substring[1]
            index = span.char_id.replica_id - 1
            if 0 <= index < len(clocks) and clocks[index][0] < count:
                creator = data.text_timestamp.clock[index]
                expected = tables._span(index + 1, 0, count)
                expected.child.append(2)
                need(span == expected and creator.replica_uuid == data.mergeable_data_object_uuid_item[0]
                     and clocks[index][1] == 1 and tuple(data.mergeable_data_object_key_item) == tables._KEYS
                     and tuple(data.mergeable_data_object_type_item) == tables._TYPES)
                creator.replica_clock[0].clock = count
                clocks[index] = (count, 1)
        tables._replace_cell_history(markers, clocks)


def _object_clock(data, actor):
    ids, vector = data.mergeable_data_object_uuid_item, data.object_timestamp.clock
    need([c.replica_index for c in vector] == list(range(len(vector))) and
         not any(c.subclock for c in vector) and len(set(ids)) == len(ids) >= len(vector) > 0)
    if actor in ids[:len(vector)]:
        slot = ids[:len(vector)].index(actor)
        value = max(c.clock for c in vector) + 2
        need(value < 0xffffffff, "limit")
        vector[slot].clock = value
        return slot, value
    if actor not in ids:
        ids.append(actor)
    elif ids[-1] != actor:
        # Another editor can have appended UUIDs since this actor's cell
        # edit. Move only its unreferenced text UUID to the end before the SDK
        # inserts it into the object-clock prefix. Preserve every logical ID.
        index = list(ids).index(actor)
        graph = tables._TableGraph(data)
        for entry in data.mergeable_data_object_entry:
            if entry.HasField("custom_map") and graph.type_name(entry.custom_map.type) == tables._TYPES[2]:
                for item in entry.custom_map.map_entry:
                    slot = item.value.unsigned_integer_value
                    need(graph.key_name(item.key) == "UUIDIndex" and slot != index and slot < len(ids))
                    if slot > index:
                        item.value.unsigned_integer_value -= 1
        ids.append(ids.pop(index))
    return tables._join_object_clock(data)


def _resize(data, grid, rows, cols, actor):
    # Work on the verified graph in place. The SDK's plain-text resize rejects
    # phone run timestamps. Reserve through the same path as styled cell edits
    # so existing runs, end markers, tombstones and replica IDs stay intact.
    graph = tables._TableGraph(data)
    for axis, old, new in (("row", len(grid), rows), ("column", len(grid[0]), cols)):
        if old == new:
            continue
        refs = graph.root_references()
        row_axis, row_keys = tables._checked_axis(graph, refs["crRows"])
        col_axis, _ = tables._checked_axis(graph, refs["crColumns"])
        target = row_axis if axis == "row" else col_axis
        columns = graph.entry(refs["cellColumns"], "dictionary").dictionary
        resize = tables._TableResizeGraph(graph, target, row_keys, columns, axis)
        markers = target.ordering.array.contents
        stamp, clock = document.reserve(data.text_timestamp, tables._table_text_nodes(data), actor, max(0, new - old))
        replica, tick = _object_clock(data, actor)
        removed = set()
        for position in range(old, new):
            resize.insert(position, replica, tick)
        for position in reversed(range(new, old)):
            removed.update(resize.delete(position))
        document.splice(markers, [(min(old, new), old, max(0, new - old))], stamp, clock)
        markers.note_text = document.OBJECT * new
        del markers.attribute_run[new:]
        for _ in range(old, new):
            markers.attribute_run.add(length=1)
        tables._compact_table(data, removed)
    return graph.grid()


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
    data = _load_table(raw).mergable_data_object.mergeable_data_object_data
    grid = tables._TableGraph(data).grid()
    rows = [[cell.note_text for cell in row] for row in grid]
    _validate_cells(rows)
    result = dict(kind="table", cells=rows)
    try:
        styles = [[_cell_appearance(cell) for cell in row] for row in grid]
        if any(any(row) for row in styles):
            result["cellStyles"] = styles
        _check_grid(data, grid)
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
    proto = _load_table(raw)
    data = proto.mergable_data_object.mergeable_data_object_data
    grid = tables._TableGraph(data).grid()
    _check_grid(data, grid)
    actor = actor or uuid4().bytes
    if len(grid) != len(rows) or len(grid[0]) != len(rows[0]):
        grid = _resize(data, grid, len(rows), len(rows[0]), actor)
    changed, count = [], 0
    for i, row in enumerate(rows):
        for j, value in enumerate(row):
            cell = grid[i][j]
            if cell.note_text == value:
                continue
            edits = document.deltas(cell.note_text, value)
            count += sum(length for _, _, length in edits)
            changed.append((cell, value, edits))
    if changed:
        nodes = tables._table_text_nodes(data)
        marker, clock = document.reserve(data.text_timestamp, nodes, actor, count)
        if actor not in data.mergeable_data_object_uuid_item:
            data.mergeable_data_object_uuid_item.append(actor)
        for cell, value, edits in changed:
            runs = _cell_runs(cell, value)
            clock = document.splice(cell, edits, marker, clock)
            cell.note_text = value
            del cell.attribute_run[:]
            cell.attribute_run.extend(runs)
    need(proto.ByteSize() <= document.LIMIT, "limit")
    result = (gzip.compress(proto.SerializeToString(), mtime=0) if compressed
              else base64.b64decode(tables._encode_table(proto)))
    verified = table_view(result)
    need(verified["cells"] == rows and not verified.get("readOnly"))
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


def resolve_previews(items, originals):
    # A saved draft can still contain the old table placeholder. It carries
    # no cells of its own. Only the exact same child can supply them.
    by_key = {o["key"]: o for o in originals}
    result = []
    for item in items:
        source = by_key.get(item["key"])
        if (item["kind"] == "preview" and item.get("name") == "表格（仅预览）" and
                source and source["kind"] == "table" and source["version"] == item.get("version") and
                item.get("cells") is None and item.get("data") is None):
            item = source
        result.append(item)
    return result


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
            fields.update(TitleEncrypted=b64("Table"), MergeableDataEncrypted=_new_table(obj["cells"]))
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
