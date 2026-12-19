#!/usr/bin/env python3
"""Build FLIRT PAT records from x86 static libraries and relocatable objects."""
import argparse
from collections import defaultdict
from io import BytesIO
from pathlib import Path
import struct
import sys


def crc16(data):
    crc = 0xffff
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = (crc >> 1) ^ (0x8408 if crc & 1 else 0)
    return int.from_bytes((crc ^ 0xffff).to_bytes(2, 'little'), 'big')


def pattern(name, code, wild):
    if not name or not all('!' <= c <= '~' for c in name) or len(code) > 65535:
        return None
    if len(code) - len(wild) < 8:
        return None

    def encode(start, end):
        return ''.join('..' if i in wild else f'{code[i]:02X}' for i in range(start, end))

    prefix = encode(0, min(len(code), 32)).ljust(64, '.')
    end = 32
    while end < min(len(code), 32 + 255) and end not in wild:
        end += 1
    crc = crc16(code[32:end])
    tail = encode(end, len(code))
    return f'{prefix} {end-32:02X} {crc:04X} {len(code):04X} :0000 {name} {tail}'.rstrip()


def functions(code, symbols, relocations):
    """For formats lacking sizes, the next public entry bounds the record."""
    symbols.sort()
    starts = sorted({symbol[0] for symbol in symbols})
    following = dict(zip(starts, starts[1:] + [len(code)]))
    for start, name, size in symbols:
        end = start + size if size else following[start]
        if not (0 <= start < end <= len(code)):
            continue
        wild = {pos - start for pos in relocations if start <= pos < end}
        yield pattern(name, code[start:end], wild)


def members(data):
    if not data.startswith(b'!<arch>\n'):
        yield data
        return
    offset = 8
    while offset < len(data):
        header = data[offset:offset+60]
        if header[58:] != b'`\n':
            raise ValueError('bad archive member')
        size = int(header[48:58])
        offset += 60
        if offset + size > len(data):
            raise ValueError('truncated archive member')
        name = header[:16].strip()
        if name not in (b'/', b'//', b'/SYM64/') and not name.startswith(b'__.SYMDEF'):
            skip = int(name[3:]) if name.startswith(b'#1/') else 0
            yield data[offset+skip:offset+size]
        offset += size + (size & 1)


def coff(data):
    machine, count, _, table, nsym, optional, _ = struct.unpack_from('<HHIIIHH', data)
    if machine not in (0x14c, 0x8664) or optional or not table:
        return
    strings = table + 18 * nsym
    symbols = defaultdict(list)
    i = 0
    while i < nsym:
        raw, value, section, kind, storage, aux = struct.unpack_from('<8sIhHBB', data, table + 18*i)
        i += 1 + aux
        if storage != 2 or kind not in (0, 0x20) or section <= 0:
            continue
        if raw[:4] == bytes(4):
            start = strings + int.from_bytes(raw[4:], 'little')
            raw = data[start:data.index(b'\0', start)]
        symbols[section].append((value, raw.rstrip(b'\0').decode('ascii'), 0))

    widths = ({1: 2, 2: 2, 6: 4, 7: 4, 10: 2, 11: 4, 20: 4} if machine == 0x14c
              else {1: 8, **dict.fromkeys(range(2, 10), 4), 10: 2, 11: 4})
    for section, entries in symbols.items():
        size, start, rel, _, nrel, _, flags = struct.unpack_from('<IIIIHHI', data, 36 + 40*(section-1))
        if not flags & 0x20 or flags & 0x1000000 or start + size > len(data):
            continue
        wild = set()
        for i in range(nrel):
            offset, _, kind = struct.unpack_from('<IIH', data, rel + 10*i)
            if kind not in widths:
                break
            wild.update(range(offset, offset + widths[kind]))
        else:
            yield from functions(data[start:start+size], entries, wild)


def elf(data):
    from elftools.elf.elffile import ELFFile
    from elftools.elf.relocation import RelocationSection
    obj = ELFFile(BytesIO(data))
    if obj['e_type'] != 'ET_REL' or obj['e_machine'] not in ('EM_386', 'EM_X86_64'):
        return
    symtab = obj.get_section_by_name('.symtab')
    if symtab is None:
        return
    symbols = defaultdict(list)
    for symbol in symtab.iter_symbols():
        section = symbol['st_shndx']
        if (isinstance(section, int) and symbol['st_info']['type'] == 'STT_FUNC'
                and symbol['st_info']['bind'] in ('STB_GLOBAL', 'STB_WEAK') and symbol['st_size']):
            symbols[section].append((symbol['st_value'], symbol.name, symbol['st_size']))
    widths = ({1: 4, 2: 4, 3: 4, 4: 4, 9: 4, 10: 4, 20: 2, 21: 2, 22: 1, 23: 1, 43: 4}
              if obj.elfclass == 32 else
              {1: 8, 2: 4, 4: 4, 9: 4, 10: 4, 11: 4, 12: 2, 13: 2, 14: 1, 15: 1, 41: 4, 42: 4})
    wild = defaultdict(set)
    for section in obj.iter_sections():
        if isinstance(section, RelocationSection):
            target = section['sh_info']
            for rel in section.iter_relocations():
                size = widths.get(rel['r_info_type'])
                if not size:
                    symbols.pop(target, None)
                    break
                offset = rel['r_offset']
                wild[target].update(range(offset, offset + size))
    for section, entries in symbols.items():
        if obj.get_section(section)['sh_flags'] & 4:
            yield from functions(obj.get_section(section).data(), entries, wild[section])


def generate(data):
    for member in members(data):
        if member.startswith(b'\x7fELF'):
            yield from elf(member)
        elif member.startswith((b'\xf0', b'\x80')):
            from omf import omf
            for code, entries, wild in omf(member):
                yield from functions(code, entries, wild)
        elif len(member) >= 20:
            yield from coff(member)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('library', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    try:
        records = sorted(set(filter(None, generate(args.library.read_bytes()))))
        if not records:
            parser.error('no eligible public functions found')
        with args.output.open('x', encoding='ascii', newline='\n') as out:
            out.writelines(record + '\n' for record in records)
            out.write('---\n')
        print(f'Wrote {len(records)} patterns to {args.output}')
    except (OSError, ValueError, IndexError, struct.error, ImportError) as error:
        sys.exit(str(error))


if __name__ == '__main__':
    main()
