"""Private inline Apple-device notes. Keep the native envelope, runs and text history."""
import base64
from dataclasses import dataclass
import gzip
import time
from uuid import uuid4
import zlib

from pyicloud.common.cloudkit import CKRecord
from pyicloud.common.cloudkit.models import CKReference
from pyicloud.services.notes import encoding as codec
from pyicloud.services.notes._constants import NOTES_ZONE_NAME
from pyicloud.services.notes.models.write import NotesWriteField
from pyicloud.services.notes.protobuf import notes_pb2 as pb
from pyicloud.services.notes.service import _IMAGE_NOTE_FIELDS
from wc_session import Failure

LIMIT = 2 * 1024 * 1024
GZIP = b"\x1f\x8b"


def _document(raw):
    # Apple's device clients use gzip. The pinned SDK checks the bounded
    # protobuf, UTF-16 run coverage and replica clocks inside a zlib envelope.
    if len(raw) > LIMIT:
        raise ValueError
    if raw.startswith(GZIP):
        stream = zlib.decompressobj(31)
        try:
            decoded = stream.decompress(raw, LIMIT + 1)
        except zlib.error:
            raise ValueError from None
        if not stream.eof or stream.unused_data or len(decoded) > LIMIT:
            raise ValueError
        raw = zlib.compress(decoded)
    return codec._load_document(raw, "complex")


def applies(record):
    return isinstance(record, CKRecord) and (not record.shortGUID or
        isinstance(raw := record.fields.get_value("TextDataEncrypted"), bytes) and raw.startswith(GZIP))


def _private(service, record, note):
    field = record.fields.get_value
    folder = field("Folder")
    if (not record.recordChangeTag or record.recordName != note.id or record.recordChangeTag != note.record_change_tag or
            not record.recordChangeTag.strip() or record.recordType != "Note" or record.deleted or
            note.is_locked or field("Deleted") or not service._is_private_record(record) or
            not set(record.fields) <= _IMAGE_NOTE_FIELDS or
            any(field(k) is not None for k in ("TextDataAsset", "FirstAttachmentThumbnail", "FirstAttachmentUTIEncrypted")) or
            not isinstance(folder, CKReference) or not folder.recordName.strip() or folder.recordName != note.folder_id or
            field("Folders") != [folder] or
            (folder.zoneID and folder.zoneID.zoneName != NOTES_ZONE_NAME) or
            (record.parent and record.parent.recordName != folder.recordName)):
        raise ValueError
    service._verify_note_source_folder(folder.recordName)
    # Require all the data needed for a lossless relocation before offering it.
    service._preserved_write_fields(record, folder.recordName)


def _plain(run):
    return (all(k.name in {"length", "timestamp", "paragraph_style"} for k, _ in run.ListFields())
            and all(k.name in {"paragraph_uuid", "style_type", "writing_direction_paragraph", "alignment"}
                    for k, _ in run.paragraph_style.ListFields())
            and len(run.paragraph_style.paragraph_uuid) in (0, 16)
            and (not run.paragraph_style.HasField("style_type") or
                 run.paragraph_style.style_type in (pb.STYLE_TYPE_TITLE, pb.STYLE_TYPE_BODY)))


@dataclass(repr=False)
class NativeNote:
    record: CKRecord
    document: pb.NoteStoreProto
    title: str
    body: str
    editable: bool
    gzip: bool


def inspect(service, record, note):
    _private(service, record, note)
    raw = record.fields.get_value("TextDataEncrypted")
    if not isinstance(raw, bytes):
        raise ValueError
    document = _document(raw)
    text = document.document.note
    if (text.note_text != note.text or "\ufffc" in note.text or
            any(run.HasField("attachment_info") for run in text.attribute_run)):
        raise ValueError
    heading, _, body = note.text.partition("\n")
    editable = (bool(heading.strip()) and heading == note.title and len(heading) <= 512 and
                len(note.text.encode("utf-8")) <= codec.MAX_INLINE_NOTE_BYTES and
                all(_plain(run) for run in text.attribute_run))
    return NativeNote(record, document, heading, body, editable, raw.startswith(GZIP))


def _units(text):
    return len(text.encode("utf-16-le")) // 2


def _splice(note, start, stop, length):
    if start < stop:
        codec._splice_history(note, start, stop, length)
        return
    # A pure insertion has no selected character to replace. Split the span at
    # its UTF-16 offset without tombstoning a neighbouring letter or emoji.
    replica, clock = codec._add_edit_replica(note, length)
    addition = pb.TextSubstring(char_id=pb.TextIdentifier(replica_id=replica, clock=clock),
                                timestamp=pb.TextIdentifier(replica_id=replica, clock=0), length=length)
    spans, pos, inserted = [], 0, False
    for span in note.substring[1:-1]:
        if span.tombstone:
            spans.append(span)
            continue
        end = pos + span.length
        if not inserted and pos <= start <= end:
            if start > pos:
                spans.append(codec._copy_span(span, 0, start - pos))
            spans.append(addition)
            if end > start:
                spans.append(codec._copy_span(span, start - pos, end - start))
            inserted = True
        else:
            spans.append(span)
        pos = end
    if not inserted:
        raise ValueError
    codec._replace_linear_spans(note, spans)


def _slice(runs, start, stop):
    pos = 0
    for part in runs:
        end = pos + part.length
        size = min(stop, end) - max(start, pos)
        if size > 0:
            run = pb.AttributeRun()
            run.CopyFrom(part)
            run.length = size
            yield run
        pos = end


def _edit(snapshot, title, body):
    doc = snapshot.document
    note = doc.document.note
    before = note.note_text
    after = title + ("\n" + body if body or "\n" in before else "")
    codec._validate_text(after)
    if before == after:
        return
    # Find boundaries as Unicode scalars first. Never bisect a surrogate pair.
    left, right, size = 0, 0, min(len(before), len(after))
    while left < size and before[left] == after[left]:
        left += 1
    while right < size - left and before[-1-right] == after[-1-right]:
        right += 1
    start = _units(before[:left])
    stop = _units(before[:len(before)-right])
    middle = after[left:len(after)-right]
    _splice(note, start, stop, _units(middle))
    runs = list(_slice(note.attribute_run, 0, start))
    lines = before.split("\n")
    templates = []
    pos = 0
    by_offset = iter(note.attribute_run)
    run, end = None, 0
    for line in lines:
        while end <= pos:
            run = next(by_offset, None)
            if run is None:
                break
            end += run.length
        templates.append(run)
        pos += _units(line) + 1
    line_index = before[:left].count("\n")
    inserted_lines = middle.split("\n")
    for index, line in enumerate(inserted_lines):
        length = _units(line) + (index < len(inserted_lines) - 1)
        if not length:
            continue
        part = pb.AttributeRun(length=length, timestamp=int(time.time()))
        template = templates[line_index] if line_index < len(templates) and index == 0 else None
        if template is not None:
            part.paragraph_style.CopyFrom(template.paragraph_style)
        else:
            part.paragraph_style.paragraph_uuid = uuid4().bytes
            if line_index == 0:
                part.paragraph_style.style_type = pb.STYLE_TYPE_TITLE
        runs.append(part)
        line_index += 1
    runs.extend(_slice(note.attribute_run, stop, _units(before)))
    del note.attribute_run[:]
    note.attribute_run.extend(runs)
    note.note_text = after
    if doc.ByteSize() > LIMIT:
        raise ValueError


def submit(service, snapshot, folder, action, title, body):
    record = snapshot.record
    fields = service._preserved_write_fields(record, folder)
    now = time.time_ns() // 1_000_000
    if action == "update":
        if not snapshot.editable:
            raise Failure("readonly")
        body = body.removesuffix("\n")
        _edit(snapshot, title, body)
        data = snapshot.document.SerializeToString()
        encoded = gzip.compress(data, mtime=0) if snapshot.gzip else zlib.compress(data)
        if _document(encoded) != snapshot.document:
            raise Failure("complex")
        for key, content in (("TitleEncrypted", title.encode()), ("TextDataEncrypted", encoded),
                             ("SnippetEncrypted", " ".join(body.split())[:200].encode())):
            fields[key] = NotesWriteField(value=base64.b64encode(content).decode("ascii"))
        fields["ModificationDate"] = NotesWriteField(value=now)
    else:
        # Moving is a folder-only change. Never reserialize the native document.
        if action == "trash":
            service._verify_note_source_folder(folder)
        elif action in ("move", "restore"):
            service._verify_private_folder_chain(folder)
        else:
            raise Failure("input")
        fields["FoldersModificationDate"] = NotesWriteField(value=now)
        if action == "restore":
            fields["ModificationDate"] = NotesWriteField(value=now)
    return service._submit_note_update(record, folder, fields)
