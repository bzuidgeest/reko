#region License
/*
 * Copyright (C) 1999-2026 John Källén.
 *
 * This program is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2, or (at your option)
 * any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program; see the file COPYING.  If not, write to
 * the Free Software Foundation, 675 Mass Ave, Cambridge, MA 02139, USA.
 */
#endregion

using Reko.Arch.X86;
using Reko.Core;
using Reko.Core.Expressions;
using Reko.Core.Types;
using System;
using System.Collections.Generic;

namespace Reko.Environments.Msdos
{
    public partial class MsdosPlatform : IPlatformMemory
    {
        private readonly Lazy<PcMemory> pcMemory = new();

        Expression? IPlatformMemory.ResolveMemoryAccess(Address address, long size)
        {
            if (Architecture is not X86ArchitectureReal || !address.IsRealMode ||
                size is not (1 or 2 or 4 or 8) || address.Offset + (ulong) size > 0x10000)
                return null;
            // Do not wrap at 1 MiB. The state of the A20 gate is unknown.
            return pcMemory.Value.Resolve(address.ToLinear(), (int) size);
        }

        // Standard IBM PC real-mode layout. See doc/msdos-system-memory.md.
        // Keep these objects separate from the file's segments and type store.
        private sealed class PcMemory
        {
            private readonly Dictionary<int, (Identifier Region, StructureField Field, int Displacement)> fields = new();
            private readonly Identifier vectors;
            private readonly StructureField[] entries = new StructureField[256];
            private readonly UnionAlternative pointer;
            private readonly UnionAlternative parts;
            private readonly StructureField offset;
            private readonly StructureField segment;
            private readonly Identifier graphics = Bytes("egaVgaMemory", 0x10000);
            private readonly Identifier mono = Bytes("monochromeVideoMemory", 0x8000);
            private readonly Identifier color = Bytes("colorVideoMemory", 0x8000);
            private readonly Identifier videoRom = Bytes("videoBiosWindow", 0x8000);
            private readonly Identifier font = Bytes("biosGraphicsFont8x8", 128 * 8);
            private readonly Identifier systemRom = Bytes("systemBiosWindow", 0x10000);

            public PcMemory()
            {
                var words = new StructureType("FarAddress", 4, true);
                offset = words.Fields.Add(0, PrimitiveType.Word16, "offset");
                segment = words.Fields.Add(2, PrimitiveType.SegmentSelector, "segment");
                var vector = new UnionType("InterruptVector", null, true);
                pointer = vector.AddAlternative(PrimitiveType.SegPtr32);
                pointer.Name = "address";
                parts = vector.AddAlternative(words);
                parts.Name = "parts";
                var ivt = new StructureType("InterruptVectorTable", 0x400, true);
                vectors = Identifier.Global("interruptVectors", ivt);
                for (int i = 0; i < entries.Length; ++i)
                    entries[i] = ivt.Fields.Add(i * 4, vector, $"int{i:X2}{InterruptName(i)}");

                var bios = Identifier.Global("biosData", new StructureType("BiosDataArea", 0x100, true));
                var dos = Identifier.Global("dosData", new StructureType("DosDataArea", 0x34, true));
                var rom = Identifier.Global("biosIdentification", new StructureType("BiosIdentification", 16, true));

                void Add(Identifier region, int start, int pos, string name, DataType type, int count = 1)
                {
                    if (count > 1)
                        type = new ArrayType(type, count);
                    var field = ((StructureType) region.DataType).Fields.Add(pos, type, name);
                    for (int i = 0; i < type.Size; ++i)
                        fields.Add(start + pos + i, (region, field, i));
                }
                void B(int pos, string name, int count = 1) => Add(bios, 0x400, pos, name, PrimitiveType.Byte, count);
                void W(int pos, string name, int count = 1) => Add(bios, 0x400, pos, name, PrimitiveType.Word16, count);
                void D(int pos, string name) => Add(bios, 0x400, pos, name, PrimitiveType.Word32);
                void Far(int pos, string name) => Add(bios, 0x400, pos, name, PrimitiveType.SegPtr32);

                W(0x00, "serialPortBase", 4);
                W(0x08, "parallelPortBase", 3);
                W(0x0E, "ebdaSegmentOrLpt4");
                W(0x10, "equipmentFlags");
                B(0x12, "pcJrInfraredKeyboardErrors");
                W(0x13, "conventionalMemoryKB");
                B(0x16, "ps2BiosControlFlags");
                B(0x17, "keyboardFlags");
                B(0x18, "keyboardFlags2");
                B(0x19, "altKeypadValue");
                W(0x1A, "keyboardBufferHead");
                W(0x1C, "keyboardBufferTail");
                W(0x1E, "keyboardBuffer", 16);
                B(0x3E, "floppyRecalibration");
                B(0x3F, "floppyMotorStatus");
                B(0x40, "floppyMotorTimeout");
                B(0x41, "floppyStatus");
                B(0x42, "floppyControllerResults", 7);
                B(0x49, "videoMode");
                W(0x4A, "screenColumns");
                W(0x4C, "videoPageSize");
                W(0x4E, "videoPageOffset");
                W(0x50, "cursorPosition", 8);
                B(0x60, "cursorEndScanLine");
                B(0x61, "cursorStartScanLine");
                B(0x62, "activeVideoPage");
                W(0x63, "crtControllerPort");
                B(0x65, "videoModeControl");
                B(0x66, "colorPalette");
                Far(0x67, "protectedModeReturn");
                D(0x6C, "timerTicks");
                B(0x70, "midnightRollover");
                B(0x71, "ctrlBreakFlag");
                W(0x72, "warmBootFlag");
                B(0x74, "hardDiskStatus");
                B(0x75, "hardDiskCount");
                B(0x76, "hardDiskControl");
                B(0x77, "hardDiskPortOffset");
                B(0x78, "parallelTimeout", 4);
                B(0x7C, "serialTimeout", 4);
                W(0x80, "keyboardBufferStart");
                W(0x82, "keyboardBufferEnd");
                B(0x84, "screenRowsMinusOne");
                W(0x85, "characterHeight");
                B(0x87, "videoModeOptions");
                B(0x88, "videoSwitches");
                B(0x89, "vgaSettings");
                B(0x8A, "displayCombinationIndex");
                B(0x8B, "floppyDataRate");
                B(0x8C, "hardDiskControllerStatus");
                B(0x8D, "hardDiskError");
                B(0x8E, "hardDiskInterruptFlag");
                B(0x8F, "diskControllerFlags");
                B(0x90, "floppyMediaState", 4);
                B(0x94, "floppyTrack", 2);
                B(0x96, "keyboardMode");
                B(0x97, "keyboardLedFlags");
                Far(0x98, "rtcWaitFlagAddress");
                D(0x9C, "rtcWaitMicroseconds");
                B(0xA0, "rtcWaitFlags");
                B(0xA1, "lanDmaFlags");
                B(0xA2, "lanStatus", 2);
                Far(0xA4, "savedHardDiskVector");
                Far(0xA8, "videoSaveTable");
                B(0xB4, "convertibleKeyboardNmiFlags");
                D(0xB5, "convertibleKeyboardBreakFlags");
                B(0xB9, "convertiblePort60Queue");
                B(0xBA, "convertibleLastScanCode");
                B(0xBB, "convertibleNmiBufferHead");
                B(0xBC, "convertibleNmiBufferTail");
                B(0xBD, "convertibleNmiScanCodes", 16);
                W(0xCE, "dayCounter");
                B(0xF0, "applicationCommunication", 16);

                Add(dos, 0x500, 0x00, "printScreenStatus", PrimitiveType.Byte);
                Add(dos, 0x500, 0x01, "basicWorkArea", PrimitiveType.Byte, 3);
                Add(dos, 0x500, 0x04, "singleFloppyDrive", PrimitiveType.Byte);
                Add(dos, 0x500, 0x05, "postWorkArea", PrimitiveType.Byte, 10);
                Add(dos, 0x500, 0x0F, "basicShellFlag", PrimitiveType.Byte);
                Add(dos, 0x500, 0x10, "basicDefaultSegment", PrimitiveType.Word16);
                Add(dos, 0x500, 0x12, "basicTimerVector", PrimitiveType.SegPtr32);
                Add(dos, 0x500, 0x16, "basicBreakVector", PrimitiveType.SegPtr32);
                Add(dos, 0x500, 0x1A, "basicErrorVector", PrimitiveType.SegPtr32);
                Add(dos, 0x500, 0x20, "dynamicStorage", PrimitiveType.Word16);
                Add(dos, 0x500, 0x22, "floppyInitTable", PrimitiveType.Byte, 14);
                Add(dos, 0x500, 0x30, "modeData", PrimitiveType.Byte, 4);

                var videoHeader = Identifier.Global("videoBiosHeader", new StructureType("VideoBiosHeader", 3, true));
                Add(videoHeader, 0xC0000, 0, "signature", PrimitiveType.Word16);
                Add(videoHeader, 0xC0000, 2, "sizeIn512ByteBlocks", PrimitiveType.Byte);

                Add(rom, 0xFFFF0, 0, "resetVector", PrimitiveType.Byte, 5);
                Add(rom, 0xFFFF0, 5, "releaseDate", PrimitiveType.Byte, 8);
                Add(rom, 0xFFFF0, 14, "machineModel", PrimitiveType.Byte);
            }

            private static Identifier Bytes(string name, int count) =>
                Identifier.Global(name, new ArrayType(PrimitiveType.Byte, count));

            private static FieldAccess Member(Expression parent, Field field) =>
                new FieldAccess(field.DataType, parent, field);

            public Expression? Resolve(ulong linear, int size)
            {
                if (linear >= 0x100000)
                    return null;
                int address = (int) linear;
                if (address < 0x400)
                {
                    int part = address % 4;
                    var entry = Member(vectors, entries[address / 4]);
                    if (part == 0 && size == 4)
                        return Member(entry, pointer);
                    if (size == 2 && (part == 0 || part == 2))
                        return Member(Member(entry, parts), part == 0 ? offset : segment);
                    return View(entry, part, size);
                }
                if (fields.TryGetValue(address, out var item))
                {
                    return View(Member(item.Region, item.Field), item.Displacement, size);
                }
                return address switch
                {
                    >= 0xA0000 and < 0xB0000 => View(graphics, address - 0xA0000, size),
                    >= 0xB0000 and < 0xB8000 => View(mono, address - 0xB0000, size),
                    >= 0xB8000 and < 0xC0000 => View(color, address - 0xB8000, size),
                    >= 0xC0000 and < 0xC8000 => View(videoRom, address - 0xC0000, size),
                    >= 0xFFA6E and < 0xFFE6E => View(font, address - 0xFFA6E, size),
                    >= 0xF0000 => View(systemRom, address - 0xF0000, size),
                    _ => null
                };
            }

            // Preserve the exact byte displacement and width for partial fields,
            // unaligned video words and multi-byte reads from byte arrays.
            private static Expression? View(Expression field, int pos, int size)
            {
                if (pos + size > field.DataType.Size)
                    return null;
                if (field.DataType is ArrayType array && size == array.ElementType.Size && pos % size == 0)
                    return new ArrayAccess(array.ElementType, field, Constant.Word16((ushort) (pos / size)));
                if (pos == 0 && size == field.DataType.Size && field.DataType is not ArrayType)
                    return field;
                var m = new ExpressionEmitter();
                var bytes = new PointerType(PrimitiveType.Byte, 32);
                Expression p = m.Cast(bytes, m.AddrOf(new PointerType(field.DataType, 32), field));
                if (pos != 0)
                    p = m.IAdd(p, pos);
                var type = PrimitiveType.CreateWord(size * 8);
                return new Dereference(type, size == 1 ? p : m.Cast(new PointerType(type, 32), p));
            }

            // Conventional PC/AT and DOS assignments. Retain the vector number
            // even for installed services and software-defined entries.
            private static string InterruptName(int n) => n switch
            {
                0x00 => "DivideError", 0x01 => "SingleStep", 0x02 => "Nmi",
                0x03 => "Breakpoint", 0x04 => "Overflow", 0x05 => "PrintScreen",
                0x06 => "InvalidOpcode", 0x07 => "CoprocessorUnavailable",
                0x08 => "SystemTimer", 0x09 => "KeyboardIrq", 0x0A => "Irq2",
                0x0B => "SerialIrq3", 0x0C => "SerialIrq4", 0x0D => "Irq5",
                0x0E => "FloppyIrq", 0x0F => "PrinterIrq",
                0x10 => "Video", 0x11 => "Equipment", 0x12 => "MemorySize",
                0x13 => "Disk", 0x14 => "Serial", 0x15 => "SystemServices",
                0x16 => "Keyboard", 0x17 => "Printer", 0x18 => "RomBasic",
                0x19 => "Bootstrap", 0x1A => "TimeOfDay", 0x1B => "CtrlBreak",
                0x1C => "TimerTick", 0x1D => "VideoParameters", 0x1E => "FloppyParameters",
                0x1F => "GraphicsFont", 0x20 => "Terminate", 0x21 => "DosServices",
                0x22 => "TerminateAddress", 0x23 => "CtrlC", 0x24 => "CriticalError",
                0x25 => "AbsoluteDiskRead", 0x26 => "AbsoluteDiskWrite",
                0x27 => "StayResident", 0x28 => "DosIdle", 0x29 => "FastConsole",
                0x2A => "Network", 0x2E => "CommandInterpreter", 0x2F => "Multiplex",
                0x31 => "Dpmi", 0x33 => "Mouse", >= 0x34 and <= 0x3E => "FloatingPoint",
                0x3F => "OverlayManager", 0x40 => "Diskette", 0x41 => "Disk0Parameters",
                0x42 => "RelocatedVideo", 0x43 => "VideoFont", 0x44 => "GraphicsFont",
                0x46 => "Disk1Parameters", 0x4A => "Alarm", 0x5C => "NetBios",
                0x67 => "ExpandedMemory", 0x70 => "RealTimeClock", 0x71 => "Irq9",
                0x72 => "Irq10", 0x73 => "Irq11", 0x74 => "MouseIrq",
                0x75 => "CoprocessorIrq", 0x76 => "PrimaryDiskIrq", 0x77 => "Irq15",
                _ => ""
            };
        }
    }
}
