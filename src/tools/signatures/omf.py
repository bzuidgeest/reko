"""Intel OMF public CODE segments, enumerated data and FIXUPP relocation masks."""
from collections import defaultdict
from io import BytesIO


def read(stream, size):
    data = stream.read(size)
    if len(data) != size:
        raise ValueError('truncated OMF record')
    return data


def number(stream, size=1):
    return int.from_bytes(read(stream, size), 'little')


def index(stream):
    first = number(stream)
    return ((first & 127) << 8) | number(stream) if first >= 128 else first


def text(stream):
    return read(stream, number(stream)).decode('ascii', 'replace')


def fixups(stream, width, length):
    sizes = {0: 1, 1: 2, 2: 2, 3: 4, 4: 1, 5: 2, 9: 4, 11: 6, 13: 4}
    while stream.tell() < length:
        first = number(stream)
        if not first & 128:  # Thread definition
            if not first & 64 or (first >> 2) & 7 < 3:
                index(stream)
            continue
        location = (first >> 2) & 15
        if location not in sizes:
            raise ValueError('unsupported OMF relocation')
        offset = ((first & 3) << 8) | number(stream)
        flags = number(stream)
        if not flags & 128 and (flags >> 4) < 3:
            index(stream)
        if not flags & 8:
            index(stream)
        if not flags & 4:
            read(stream, width)
        yield offset, sizes[location]


def omf(data):
    file = BytesIO(data)
    page = 1
    in_module = False
    while file.tell() < len(data):
        kind = number(file)
        length = number(file, 2)
        if kind == 0xf1:
            return
        if not length:
            raise ValueError('empty OMF record')
        body = BytesIO(read(file, length)[:-1])
        width = 4 if kind & 1 else 2
        if kind == 0xf0:
            page = length + 3
        elif kind == 0x80:
            in_module = True
            names = ['']
            segments = [None]
            symbols = defaultdict(list)
            masks = defaultdict(set)
            last = None
        elif not in_module:
            raise ValueError('missing OMF module header')
        elif kind == 0x96:  # LNAMES
            while body.tell() < length - 1:
                names.append(text(body))
        elif kind in (0x98, 0x99):  # SEGDEF
            flags = number(body)
            if flags >> 5 == 0:
                read(body, 3)
            size = number(body, width)
            if width == 2 and flags & 2:
                size = 65536
            index(body)
            code = names[index(body)].upper() == 'CODE'
            segments.append(bytearray(size) if code and 0 < size <= 65536 else None)
        elif kind in (0x90, 0x91):  # PUBDEF
            index(body)
            segment = index(body)
            if segment:
                while body.tell() < length - 1:
                    name = text(body)
                    offset = number(body, width)
                    index(body)
                    symbols[segment].append((offset, name, 0))
        elif kind in (0xa0, 0xa1, 0xa2, 0xa3):  # LEDATA or LIDATA
            segment = index(body)
            base = number(body, width)
            last = None
            if kind >= 0xa2:
                segments[segment] = None  # Iterated data requires expansion before fixing up.
            code = segments[segment]
            if code is not None:
                chunk = body.read()
                if base + len(chunk) > len(code):
                    raise ValueError('OMF data outside segment')
                code[base:base+len(chunk)] = chunk
                last = segment, base, len(chunk)
        elif kind in (0x9c, 0x9d) and last is not None:
            segment, base, size = last
            for offset, count in fixups(body, width, length-1):
                if offset + count > size:
                    raise ValueError('OMF fixup outside data record')
                masks[segment].update(range(base+offset, base+offset+count))
        elif kind in (0x8a, 0x8b):  # MODEND
            for segment, entries in symbols.items():
                if segments[segment] is not None:
                    yield segments[segment], entries, masks[segment]
            file.seek((-file.tell()) % page, 1)
            in_module = False
    if in_module:
        raise ValueError('missing OMF module end')
