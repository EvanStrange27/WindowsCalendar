"""A projection of the selected document. The original protobuf is the write template."""
import base64
from dataclasses import dataclass, field
from difflib import SequenceMatcher
import gzip
import math
import re
from uuid import UUID, uuid4, uuid5
import zlib

from pyicloud.services.notes import encoding as codec
from pyicloud.services.notes.protobuf import notes_pb2 as pb

from wc_native_note import _document, _units, GZIP, LIMIT
from wc_read import opaque
from wc_session import Failure

OBJECT = "\ufffc"
KINDS = {0, 1, 2, 3, 4, 100, 101, 102, 103}
BODY = pb.STYLE_TYPE_BODY
CHECK = pb.STYLE_TYPE_CHECKLIST_ITEM
MAX_OBJECTS = 128


def need(condition, code="complex"):
    if not condition:
        raise Failure(code)


def _color(color):
    def channel(value):
        return max(0, min(255, round(value * 255)))
    return "#{:02X}{:02X}{:02X}".format(channel(color.red), channel(color.green), channel(color.blue))


def appearance(run):
    style = dict(marks=run.font_weight | (4 if run.underlined else 0) | (8 if run.strikethrough else 0))
    if run.link:
        style["link"] = run.link
    if run.HasField("color"):
        style["color"] = _color(run.color)
    if run.font.font_name:
        style["font"] = run.font.font_name
    if math.isfinite(run.font.point_size) and run.font.point_size > 0:
        style["points"] = run.font.point_size
    if run.superscript:
        style["shift"] = run.superscript
    if run.highlight_color:
        style["highlight"] = run.highlight_color
    return style


def paragraph(style):
    kind = style.style_type if style.HasField("style_type") else BODY
    return dict(kind=CHECK if style.HasField("checklist") else kind, done=bool(style.checklist.done),
                indent=style.indent_amount, align=style.alignment, quote=bool(style.block_quote),
                start=style.starting_list_item_number)


def _parts(note):
    # Decode each fragment separately to reject offsets in the middle of a surrogate pair.
    raw = note.note_text.encode("utf-16-le")
    pos, line = 0, []
    for run in note.attribute_run:
        end = pos + 2 * run.length
        text = raw[pos:end].decode("utf-16-le")
        pos = end
        need((text == OBJECT) if run.HasField("attachment_info") else OBJECT not in text, "objectRange")
        fragments = text.split("\n")
        for part in fragments[:-1]:
            line.append((part + "\n", run))
            yield line
            line = []
        if fragments[-1]:
            line.append((fragments[-1], run))
    need(pos == len(raw))
    if line:
        yield line


def _push(runs, text, style):
    if not text:
        return
    if runs and not style.get("piece") and style == {k: v for k, v in runs[-1].items() if k != "text"}:
        runs[-1]["text"] += text
    else:
        runs.append(dict(text=text, **style))


def _line(parts, owner, name, links):
    line = paragraph(parts[0][1].paragraph_style) if parts else paragraph(pb.ParagraphStyle())
    runs = line["runs"] = []
    for text, run in parts:
        style = appearance(run)
        if run.HasField("attachment_info"):
            info = run.attachment_info
            need(info.attachment_identifier and info.type_uti and len(links) < MAX_OBJECTS, "objectRange")
            key = opaque("note-object", owner, name, info.attachment_identifier)
            need(key not in links, "objectRange")
            links[key] = info
            style["piece"] = key
        _push(runs, text.removesuffix("\n"), style)
    return line


def line_text(line):
    return "".join(r["text"] for r in line["runs"])


def content(lines):
    return "\n".join(map(line_text, lines))


def plain_line(text, kind=BODY):
    return dict(kind=kind, done=False, indent=0, align=0, quote=False, start=0,
                runs=[dict(text=text, marks=0)] if text else [])


def normalize(paper, body):
    """Only accept visible properties. In particular, no locators, raw protobuf fields or resource URLs."""
    lines, objects = paper.get("lines"), paper.get("objects")
    need(isinstance(lines, list) and 1 <= len(lines) <= 65536 and
         isinstance(objects, list) and len(objects) <= MAX_OBJECTS, "input")
    clean, order = [], []
    for item in lines:
        kind = item.get("kind", BODY)
        need(type(kind) is int and kind in KINDS and isinstance(item.get("runs"), list), "input")
        line = plain_line("", kind)
        for k in ("indent", "align", "start"):
            v = item.get(k, 0)
            need(type(v) is int and 0 <= v <= (4 if k == "align" else 1000000), "input")
            line[k] = v
        for k in ("done", "quote"):
            need(isinstance(item.get(k, False), bool), "input")
            line[k] = item.get(k, False)
        need(kind == CHECK or not line["done"], "input")
        for part in item["runs"]:
            text, marks = part["text"], part.get("marks", 0)
            need(isinstance(text, str) and "\n" not in text and type(marks) is int and 0 <= marks < 16, "input")
            attrs = dict(marks=marks)
            for key in ("font", "link", "piece", "color"):
                value = part.get(key)
                if value:
                    need(isinstance(value, str) and len(value) <= 8192 and "\0" not in value, "input")
                    attrs[key] = value
            for key in ("points", "shift", "highlight"):
                value = part.get(key)
                if value:
                    need(type(value) in (int, float) and math.isfinite(value), "input")
                    attrs[key] = value
            if "piece" in attrs:
                need(text == OBJECT and re.fullmatch("[0-9a-f]{32}", attrs["piece"]), "objectRange")
                order.append(attrs["piece"])
            else:
                need(OBJECT not in text, "objectRange")
            _push(line["runs"], text, attrs)
        clean.append(line)
    need(content(clean) == body and len(order) == len(set(order)) and
         [item.get("key") for item in objects] == order, "objectRange")
    return clean, objects


@dataclass(repr=False)
class Page:
    proto: pb.NoteStoreProto
    raw: bytes
    compressed: bool
    heading: bool
    gap: bool
    title: str
    lines: list
    header: list
    parts: list
    links: dict
    children: dict = field(default_factory=dict)
    preview: bool = False


def read(raw, owner, name, title):
    return _project(_document(raw), raw, owner, name, title)


def _project(doc, raw, owner, name, title):
    note = doc.document.note
    need(0 < len(note.attribute_run) <= 65536 and note.note_text.count("\n") <= 65535, "limit")
    need(all(r.length > 0 for r in note.attribute_run))
    compressed = raw.startswith(GZIP)
    parts = list(_parts(note))
    first, br, rest = note.note_text.partition("\n")
    # Photos, drawings, and imported documents can start directly with content.
    heading = bool(title and first == title and OBJECT not in first)
    gap = bool(heading and not compressed and br and rest.startswith("\n"))
    count = int(heading) + int(gap)
    header, parts = parts[:count], parts[count:] or [[]]
    links = {}
    lines = [_line(line, owner, name, links) for line in parts]
    return Page(doc, raw, compressed, heading, gap, title, lines, header, parts, links)


def empty(title):
    raw = base64.b64decode(codec.encode_new_note(title, "").body)
    page = read(raw, "", "", title)
    page.gap = True
    return page


def _changes(before, after):
    """Keep exact prefix and suffix. Bound work for long, repetitive paragraphs."""
    size = min(len(before), len(after))
    a = b = 0
    while a < size and before[a] == after[a]:
        a += 1
    while b < size - a and before[-b-1] == after[-b-1]:
        b += 1
    if a:
        yield "equal", 0, a, 0, a
    i, j = len(before) - b, len(after) - b
    if a < i or a < j:
        if (i - a) * (j - a) <= 500000:
            for tag, l, r, x, y in SequenceMatcher(None, before[a:i], after[a:j], autojunk=False).get_opcodes():
                yield tag, a+l, a+r, a+x, a+y
        else:
            yield "replace", a, i, a, j
    if b:
        yield "equal", i, len(before), j, len(after)


def _origins(before, after):
    for _, start, stop, x, y in _changes(before, after):
        for i in range(y - x):
            yield start + i if start + i < stop else None


def _apply_text(run, attrs):
    # Unknown and non-presentational attributes stay on the original run.
    old = appearance(run)
    for name, mask in (("font_weight", 3), ("underlined", 4), ("strikethrough", 8)):
        value = attrs["marks"] & mask
        if value != old["marks"] & mask:
            if value:
                setattr(run, name, value if mask == 3 else 1)
            else:
                run.ClearField(name)
    for key, name in (("link", "link"), ("shift", "superscript"), ("highlight", "highlight_color")):
        if attrs.get(key) != old.get(key):
            if attrs.get(key):
                setattr(run, name, attrs[key])
            else:
                run.ClearField(name)
    if attrs.get("color") != old.get("color"):
        run.ClearField("color")
        if attrs.get("color"):
            need(re.fullmatch("#[0-9a-fA-F]{6}", attrs["color"]), "input")
            run.color.red, run.color.green, run.color.blue = (v / 255 for v in bytes.fromhex(attrs["color"][1:]))
            run.color.alpha = 1
    for key, name in (("font", "font_name"), ("points", "point_size")):
        if attrs.get(key) != old.get(key):
            if attrs.get(key):
                setattr(run.font, name, attrs[key])
            else:
                run.font.ClearField(name)
    if run.HasField("font") and not run.font.ListFields():
        run.ClearField("font")


def _apply_paragraph(style, target, identity):
    old = paragraph(style)
    if old["kind"] != target["kind"]:
        style.style_type = target["kind"]
    if target["kind"] == CHECK:
        if not style.checklist.uuid:
            style.checklist.uuid = identity
        if not style.checklist.HasField("done") or old["done"] != target["done"]:
            style.checklist.done = int(target["done"])
    elif style.HasField("checklist"):
        style.ClearField("checklist")
    for key, name in (("indent", "indent_amount"), ("align", "alignment"),
                      ("quote", "block_quote"), ("start", "starting_list_item_number")):
        if old[key] != target[key]:
            if target[key]:
                setattr(style, name, int(target[key]))
            else:
                style.ClearField(name)


def _styled(parts, line, end, links, heading=False):
    old = "".join(text for text, run in parts)
    target = line_text(line) + end
    if not target:
        return
    template = parts[0][1].paragraph_style if parts else pb.ParagraphStyle(paragraph_uuid=uuid4().bytes)
    identity = template.checklist.uuid or uuid4().bytes
    previous = [run for text, run in parts for _ in text]
    origins = list(_origins(old, target))
    last = previous[-1] if previous and old.endswith("\n") else None
    pos = 0
    for attrs in line["runs"] + ([dict(text="\n")] if end else []):
        stop = pos + len(attrs["text"])
        while pos < stop:
            at = origins[pos]
            source = previous[at] if at is not None else None
            i = pos + 1
            while i < stop and (previous[origins[i]] if origins[i] is not None else None) is source:
                i += 1
            if source is None and heading and previous:
                source = previous[min(len(previous) - 1, max(0, pos - 1))]
            if target[pos] == "\n":
                source = last
            run = pb.AttributeRun()
            if source is not None:
                run.CopyFrom(source)
            else:
                run.paragraph_style.CopyFrom(template)
            run.length = _units(target[pos:i])
            if not heading and target[pos] != "\n":
                _apply_text(run, attrs)
            if not heading:
                _apply_paragraph(run.paragraph_style, line, identity)
            elif not parts:
                run.paragraph_style.style_type = pb.STYLE_TYPE_TITLE
            if not run.paragraph_style.ListFields():
                run.ClearField("paragraph_style")
            if attrs.get("piece"):
                run.attachment_info.CopyFrom(links[attrs["piece"]])
            else:
                run.ClearField("attachment_info")
            yield run
            pos = i


def _coalesce(parts):
    # Rejoin pieces of the very same original span, including a terminating LF.
    previous = None
    for run in parts:
        if previous is not None and not run.HasField("attachment_info"):
            length = run.length
            run.length = previous.length
            if run == previous:
                previous.length += length
                continue
            run.length = length
        if previous is not None:
            yield previous
        previous = run
    if previous is not None:
        yield previous


def local_actor(token, name):
    # A random namespace is kept only in this account's encrypted archive.
    # Different installations and different documents use unrelated actors.
    if token is None:
        return uuid4().bytes
    need(isinstance(token, str) and re.fullmatch("[0-9a-fA-F]{32}", token), "input")
    return uuid5(UUID(hex=token), "Note/" + name).bytes


def reserve(vector, notes, actor, length):
    """Reserve disjoint character IDs and a fresh style timestamp for one save."""
    actors = vector.clock
    ids = [r.replica_uuid for r in actors]
    need(len(actor) == 16 and ids and ids == sorted(set(ids)))
    slot = sum(uid < actor for uid in ids)
    clock = max(r.replica_clock[0].clock for r in actors)
    style = max(r.replica_clock[1].clock for r in actors)
    need(clock + length < 0xffffffff and style + 1 < 0xffffffff, "limit")
    if actor not in ids:
        need(len(ids) + 1 < 256, "limit")
        for doc in notes:
            for span in doc.substring:
                for ident in (span.char_id, span.timestamp):
                    need(ident.replica_id <= len(ids))
                    if ident.replica_id > slot:
                        ident.replica_id += 1
        replica = pb.TextVectorTimestamp.Replica(replica_uuid=actor)
        replica.replica_clock.add()
        replica.replica_clock.add()
        actors.insert(slot, replica)
    actors[slot].replica_clock[0].clock = clock + length
    actors[slot].replica_clock[1].clock = style + 1
    return pb.TextIdentifier(replica_id=slot + 1, clock=style), clock


def deltas(source, target):
    edits = [p for p in _changes(source, target) if p[0] != "equal"]
    if len(edits) > 16:
        edits = [("replace", edits[0][1], edits[-1][2], edits[0][3], edits[-1][4])]
    return [(_units(source[:first]), _units(source[:last]), _units(target[left:right]))
            for _, first, last, left, right in edits]


def splice(note, edits, marker, clock):
    """Apply offsets in reverse order. Preserve tombstones and both adjacent character IDs."""
    for first, last, length in reversed(edits):
        spans = []
        extra = pb.TextSubstring(char_id=pb.TextIdentifier(replica_id=marker.replica_id, clock=clock),
                                 timestamp=marker, length=length) if length else None
        clock += length
        if first < last:
            for span, selected in codec._split_visible_range(note, first, last):
                if selected:
                    if extra is not None:
                        spans.append(extra)
                        extra = None
                    span.tombstone = True
                    span.timestamp.CopyFrom(marker)
                spans.append(span)
        else:
            pos = 0
            for span in note.substring[1:-1]:
                if span.tombstone:
                    spans.append(span)
                    continue
                end = pos + span.length
                if extra is None or first >= end:
                    spans.append(span)
                else:
                    need(pos <= first)
                    if pos < first:
                        spans.append(codec._copy_span(span, 0, first - pos))
                    spans.append(extra)
                    extra = None
                    spans.append(codec._copy_span(span, first - pos, end - first))
                pos = end
            if extra is not None:
                need(pos == first)
                spans.append(extra)
                extra = None
        need(extra is None)
        codec._replace_linear_spans(note, spans)
    return clock


def _touch_styles(note, ranges, marker):
    if not ranges:
        return
    spans, pos, slot = [], 0, 0
    for span in note.substring[1:-1]:
        if span.tombstone:
            spans.append(span)
            continue
        end = pos + span.length
        cursor = pos
        while cursor < end:
            while slot < len(ranges) and cursor >= ranges[slot][1]:
                slot += 1
            active = slot < len(ranges) and cursor >= ranges[slot][0]
            stop = min(end, ranges[slot][int(active)]) if slot < len(ranges) else end
            part = codec._copy_span(span, cursor - pos, stop - cursor)
            if active:
                part.timestamp.CopyFrom(marker)
            spans.append(part)
            cursor = stop
        pos = end
    codec._replace_linear_spans(note, spans)


def encode(page, title, lines, links, creating=False, actor=None):
    need(not page.preview, "readonly")
    # A table may be the only change. Keep the device's exact compression, history
    # and run boundaries in that case, including spans that cross paragraphs.
    if not creating and title == page.title and lines == page.lines and links == page.links:
        return page.raw
    doc = pb.NoteStoreProto()
    doc.CopyFrom(page.proto)
    note = doc.document.note
    source = note.note_text
    body = content(lines)
    codec._validate_text(title)
    codec._validate_text(body.replace(OBJECT, " "))
    has_body = bool(body or lines != [plain_line("")] or page.parts[0] and page.lines == lines)
    header = title if page.heading else ""
    if page.heading and (has_body or "\n" in source):
        header += "\n"
    if page.heading and page.gap and has_body:
        header += "\n"
    terminal = "\n" if has_body and (not page.compressed or source.endswith("\n") or
                                     body.endswith("\n") or not body) else ""
    target = header + body + terminal
    need(target and len(target.encode("utf-8")) <= codec.MAX_INLINE_NOTE_BYTES, "limit")
    runs, changed = [], []
    carry = None

    def keep(parts):
        nonlocal carry
        for text, run in parts:
            if carry is run:
                runs[-1].length += _units(text)
            else:
                copy = pb.AttributeRun()
                copy.CopyFrom(run)
                copy.length = _units(text)
                runs.append(copy)
                carry = run

    if page.heading:
        old = page.header[0]
        sep = "\n" if header.endswith("\n") else ""
        if title + sep == "".join(text for text, _ in old):
            keep(old)
        else:
            runs.extend(_coalesce(_styled(old, plain_line(title, 0), sep, links, heading=True)))
        if header.endswith("\n\n"):
            if len(page.header) == 2:
                keep(page.header[1])
            else:
                carry = None
                runs.append(pb.AttributeRun(length=1, paragraph_style=pb.ParagraphStyle(style_type=BODY)))
    pos = _units(header)
    origins = _origins(list(map(line_text, page.lines)), list(map(line_text, lines)))
    for index, (line, origin) in enumerate(zip(lines, origins)):
        br = "\n" if index + 1 < len(lines) else terminal
        fragment = line_text(line) + br
        end = pos + _units(fragment)
        parts = page.parts[origin] if origin is not None else []
        unchanged = origin is not None and line == page.lines[origin]
        if unchanged and fragment == "".join(text for text, run in parts):
            keep(parts)
        else:
            carry = None
            runs.extend(_coalesce(_styled(parts, line, br, links)))
            if end > pos and not unchanged:
                changed.append((pos, end))
        pos = end

    if creating:
        note.substring[1].length = _units(target)
        note.timestamp.clock[0].replica_clock[0].clock = _units(target)
    else:
        edits = deltas(source, target)
        if edits or changed:
            size = sum(count for _, _, count in edits)
            marker, clock = reserve(note.timestamp, [note], actor or uuid4().bytes, size)
            splice(note, edits, marker, clock)
            _touch_styles(note, changed, marker)
    note.note_text = target
    del note.attribute_run[:]
    note.attribute_run.extend(runs)
    need(doc.ByteSize() <= LIMIT, "limit")
    data = doc.SerializeToString()
    encoded = gzip.compress(data, mtime=0) if page.compressed else zlib.compress(data)
    need(_document(encoded) == doc)
    return encoded


def preview(raw, owner, name, title):
    """Independently verify the visible ranges when the edit history is unfamiliar."""
    from google.protobuf.message import DecodeError
    try:
        if len(raw) <= LIMIT:
            stream = zlib.decompressobj(47)
            decoded = stream.decompress(raw, LIMIT + 1)
            if stream.eof and not stream.unused_data and len(decoded) <= LIMIT:
                doc = pb.NoteStoreProto.FromString(decoded)
                try:
                    page = _project(doc, raw, owner, name, title)
                    page.preview = True
                    return content(page.lines), page
                except (ValueError, Failure, OverflowError):
                    text = doc.document.note.note_text
                    return text.removeprefix(title + "\n").replace(OBJECT, "〔附件〕")[:1000000], None
    except (zlib.error, ValueError, DecodeError):
        pass
    return "", None
