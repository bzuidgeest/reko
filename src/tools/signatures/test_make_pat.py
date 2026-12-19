"""Run with python3 -B -m unittest discover src/tools/signatures."""
import struct
import unittest
from make_pat import generate, pattern


def record(kind, data):
    raw = struct.pack('<BH', kind, len(data)+1) + data
    return raw + bytes([-sum(raw) & 255])


class PatTests(unittest.TestCase):
    def test_crc_and_footer(self):
        data = bytes(range(1, 33)) + b'123456789\x42\xc3'
        self.assertEqual(pattern('sample', data, {41}),
                         data[:32].hex().upper() + ' 09 6E90 002B :0000 sample ..C3')

    def test_short_and_weak(self):
        self.assertIsNone(pattern('stub', b'\x90\xc3', set()))
        self.assertIsNone(pattern('stub', bytes(12), set(range(6))))

    def test_omf_library(self):
        # A 16-bit near call whose displacement is a FIXUPP location.
        code = bytes.fromhex('558BECE8000033C05DC3')
        library = record(0xf0, bytes(12))
        module = (record(0x80, b'\x01M') +
                  record(0x96, b'\x05_TEXT\x04CODE') +
                  record(0x98, b'\x48\x0a\x00\x01\x02\x00') +
                  record(0x90, b'\0\x01\x04demo\0\0\0') +
                  record(0xa0, b'\x01\0\0' + code) +
                  record(0x9c, b'\x84\x04\x56\x01') +
                  record(0x8a, b'\0'))
        module += bytes(-len(module) % 16)
        library += module + module + record(0xf1, bytes(12))
        expected = '558BECE8....33C05DC3'.ljust(64, '.') + ' 00 0000 000A :0000 demo'
        self.assertEqual(list(generate(library)), [expected, expected])

    def test_coff_archive(self):
        code = bytes.fromhex('558BECE80000000033C05DC3')
        header = struct.pack('<HHIIIHH', 0x14c, 1, 0, 82, 1, 0, 0)
        section = struct.pack('<8sIIIIIIHHI', b'.text', 0, 0, 12, 60, 72, 0, 1, 0, 0x60000020)
        relocation = struct.pack('<IIH', 4, 0, 20)
        symbol = struct.pack('<8sIhHBB', b'_demo', 0, 1, 0x20, 2, 0)
        obj = header + section + code + relocation + symbol + struct.pack('<I', 4)
        archive = b'!<arch>\n' + b'demo.obj/'.ljust(48) + b'104       `\n' + obj
        self.assertEqual(list(generate(archive)),
                         ['558BECE8........33C05DC3'.ljust(64, '.') + ' 00 0000 000C :0000 _demo'])

    def test_bad_archive(self):
        with self.assertRaises(ValueError):
            list(generate(b'!<arch>\ntruncated'))
