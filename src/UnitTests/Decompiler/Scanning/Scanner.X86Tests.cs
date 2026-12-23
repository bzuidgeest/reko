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

using NUnit.Framework;
using Reko.Arch.X86;
using Reko.Arch.X86.Assembler;
using Reko.Core;
using Reko.Core.Code;
using Reko.Core.Loading;
using Reko.Core.Output;
using Reko.Core.Types;
using Reko.Core.Services;
using Reko.Environments.Msdos;
using Reko.Scanning;
using Reko.Services;
using Reko.UnitTests.Mocks;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;

namespace Reko.UnitTests.Decompiler.Scanning
{
    [TestFixture]
    public class Scanner_x86Tests
    {
        private IntelArchitecture arch;
        private Scanner scanner;
        private Program program;
        private ServiceContainer sc;

        private void BuildTest16(Action<X86Assembler> asmProg)
        {
            sc = new ServiceContainer();
            sc.AddService<IFileSystemService>(new FileSystemService());
            arch = new X86ArchitectureReal(sc, "x86-real-16", new Dictionary<string, object>());
            BuildTest(Address.SegPtr(0x0C00, 0x0000), new MsdosPlatform(sc, arch), asmProg);
        }

        private void BuildTest32(Action<X86Assembler> asmProg)
        {
            sc = new ServiceContainer();
            arch = new X86ArchitectureFlat32(sc, "x86-protected-32", new Dictionary<string, object>());
            BuildTest(Address.Ptr32(0x00100000), new FakePlatform(sc, arch), asmProg);
        }

        private void BuildTest(Address addrBase, IPlatform platform, Action<X86Assembler> asmProg)
        {
            var sc = new ServiceContainer();
            var eventListener = new FakeDecompilerEventListener();
            sc.AddService<IEventListener>(eventListener);
            sc.AddService<IDecompilerEventListener>(eventListener);
            sc.AddService<IDecompiledFileService>(new FakeDecompiledFileService());
            sc.AddService<IFileSystemService>(new FileSystemService());
            sc.AddService<IPluginLoaderService>(new PluginLoaderService());
            var entryPoints = new List<ImageSymbol>();
            var asm = new X86Assembler(arch, addrBase, entryPoints);
            asmProg(asm);

            program = asm.GetImage();
            program.Platform = platform;
            var project = new Project { Programs = { program } };
            scanner = new Scanner(
                program,
                project.LoadedMetadata,
                new DynamicLinker(project, program, eventListener),
                sc,
                eventListener);
            scanner.EnqueueImageSymbol(ImageSymbol.Procedure(arch, addrBase), true);
            scanner.ScanImage();
        }

        private void DumpProgram(Scanner scanner)
        {
            var dasm = arch.CreateDisassembler(program.SegmentMap.Segments.Values.First().MemoryArea.CreateLeReader(0));
            foreach (var instr in dasm)
            {
                Console.Out.WriteLine("{0} {1}", instr.Address, instr);
            }
            
            foreach (Procedure proc in program.Procedures.Values)
            {
                proc.Write(true, Console.Out);
                Console.Out.WriteLine();
            }
        }

        // Search the first three of four keys. The target table has a fourth
        // valid entry too, but this dispatch cannot reach it.
        private static byte[] CountedSearch16() =>
        [
            0xB9, 3, 0,                 // mov cx,3
            0xBB, 0x20, 0,              // mov bx,20h
            0x2E, 0x8B, 0x07,           // mov ax,cs:[bx]
            0x3B, 0xC2,                 // cmp ax,dx
            0x74, 6,                    // je match
            0x83, 0xC3, 2,              // add bx,2
            0xE2, 0xF4,                 // loop search
            0xC3,                       // ret
            0x2E, 0xFF, 0x67, 8,        // match: jmp word ptr cs:[bx+8]
            0xC3, 0xC3, 0xC3, 0, 0, 0, 0, 0, 0,
            1, 0, 3, 0, 5, 0, 7, 0,
            0x17, 0, 0x18, 0, 0x17, 0, 0x19, 0
        ];

        private string RenderKeys(Address address, PrimitiveType element, out string diagnostic)
        {
            var listener = new FakeDecompilerEventListener();
            sc.AddService<IEventListener>(listener);
            var text = new StringWriter();
            var array = new ArrayType(element, 0);
            new GlobalDataWriter(program, new TextFormatter(text), false, true, sc)
                .WriteGlobalVariable(address, array, "keys");
            Assert.That(array.Length, Is.Zero);
            diagnostic = listener.LastDiagnostic;
            return text.ToString();
        }

        private void AnalyzeCountedPointers(byte count, byte increment = 0x43)
        {
            byte[] bytes =
            [
                0xB8, 0, 0x0C, 0x8E, 0xC0,  // mov ax,0C00h / mov es,ax
                0xBB, 0x20, 0,              // mov bx,20h
                0xBE, 0x24, 0,              // mov si,24h
                0xBF, 0x28, 0,              // mov di,28h
                0xB9, count, 0,             // mov cx,count
                0x26, 0x8A, 0x07,           // mov al,es:[bx]
                0x26, 0x02, 0x04,           // add al,es:[si]
                0x26, 0x88, 0x05,           // mov es:[di],al
                increment, 0x46, 0x47,      // inc bx / inc si / inc di
                0xE2, 0xF2, 0xC3,           // loop / ret
                1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13
            ];
            BuildTest16(m => m.Db(bytes));
            var listener = new FakeDecompilerEventListener();
            sc.AddService<IDecompilerEventListener>(listener);
            sc.AddService<IEventListener>(listener);
            var project = new Project { Programs = { program } };
            new Reko.Analysis.DataFlowAnalysis(program, new DynamicLinker(project, program, listener), sc).AnalyzeProgram();
            sc.RemoveService(typeof(IEventListener));
        }

        [TestCase(0x20)]
        [TestCase(0x24)]
        [TestCase(0x28)]
        public void CountedPointers_BothSourcesAndDestinationHaveTheSameExtent(int offset)
        {
            AnalyzeCountedPointers(4);
            var start = Address.SegPtr(0x0C00, (uint) offset);
            program.AddGlobalField(start + 4, PrimitiveType.Byte, "next");
            var output = RenderKeys(start, PrimitiveType.Byte, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("Estimated length 4"));
            Assert.That(output, Does.Contain("counted loop and adjacent field"));
        }

        [Test]
        public void CountedPointers_GapDoesNotEstablishLength()
        {
            AnalyzeCountedPointers(3);
            var start = Address.SegPtr(0x0C00, 0x20);
            program.AddGlobalField(start + 4, PrimitiveType.Byte, "next");
            RenderKeys(start, PrimitiveType.Byte, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("indices 0–2").And.Contain("Exact length unknown"));
        }

        [TestCase(0, 0x43)]   // LOOP wraps when initialized with zero.
        [TestCase(4, 0x4B)]   // DEC BX walks backwards.
        public void CountedPointers_RejectUnsupportedWalks(byte count, byte update)
        {
            AnalyzeCountedPointers(count, update);
            RenderKeys(Address.SegPtr(0x0C00, 0x20), PrimitiveType.Byte, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("No bounded references"));
        }

        [Test]
        public void CountedSearch_PartialScanDoesNotSizeArray()
        {
            BuildTest16(m => m.Db(CountedSearch16()));
            var output = RenderKeys(Address.SegPtr(0x0C00, 0x20), PrimitiveType.UInt16, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("indices 0–2").And.Contain("Up to 4 elements"));
            Assert.That(output, Does.Not.Contain("estimated length"));
        }

        [Test]
        public void CountedSearch_AdjacentVectorCorroboratesKeyExtent()
        {
            var bytes = CountedSearch16();
            bytes[1] = 4;
            BuildTest16(m => m.Db(bytes));
            var output = RenderKeys(Address.SegPtr(0x0C00, 0x20), PrimitiveType.UInt16, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("Estimated length 4").And.Contain("0C00:0028"));
            Assert.That(output, Does.Contain("0x07,").And.Not.Contain("0x17,"));
        }

        [Test]
        public void CountedSearch_DifferentSegmentLoadDoesNotIdentifyKeys()
        {
            var bytes = CountedSearch16();
            bytes[6] = 0x26; // mov ax,es:[bx], dispatch still uses cs:[bx+8]
            BuildTest16(m => m.Db(bytes));
            RenderKeys(Address.SegPtr(0x0C00, 0x20), PrimitiveType.UInt16, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("No bounded references"));
        }

        [Test]
        public void CountedSearch_RecoversOnlyReachableSlotsInOrder()
        {
            BuildTest16(m => m.Db(CountedSearch16()));
            var proc = program.Procedures.Values[0];
            var sw = proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>().Single();
            Assert.That(sw.Targets.Select(b => b.Address.Offset), Is.EqualTo(new[] { 0x17, 0x18, 0x17 }));
            Assert.That(proc.Statements.Any(s => s.Address.Offset == 0x19), Is.False);
        }

        [Test]
        public void CountedSearch_FlatPointerWithDifferentRegisterAndStride()
        {
            BuildTest32(m =>
            {
                m.Db(
                    0xB9, 2, 0, 0, 0,           // mov ecx,2
                    0xBE, 0x30, 0, 0x10, 0,    // mov esi,00100030h
                    0x8B, 0x06,                 // mov eax,[esi]
                    0x3B, 0xC2,                 // cmp eax,edx
                    0x74, 6,                    // je match
                    0x83, 0xC6, 4,              // add esi,4
                    0xE2, 0xF5,                 // loop search
                    0xC3,                       // ret
                    0xFF, 0x66, 0x0C,           // match: jmp [esi+0Ch]
                    0xC3, 0xC3);
                m.Db(new byte[0x30 - 0x1B]);
                m.Db(1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0);
                m.Db(0x1A, 0, 0x10, 0, 0x19, 0, 0x10, 0);
            });
            var proc = program.Procedures.Values[0];
            var sw = proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>().Single();
            Assert.That(sw.Targets.Select(b => b.Address.Offset), Is.EqualTo(new[] { 0x0010001A, 0x00100019 }));
            RenderKeys(Address.Ptr32(0x00100030), PrimitiveType.UInt32, out var diagnostic);
            Assert.That(diagnostic, Does.Contain("indices 0–1").And.Contain("Up to 3 elements"));
        }

        [Test]
        public void CountedSearch_RejectsPartialRegisterWrite()
        {
            var bytes = CountedSearch16();
            bytes[7] = 0x8A;
            bytes[8] = 0x1F; // mov bl,cs:[bx] changes part of the cursor.
            AssertNoDispatch(bytes);
        }

        [Test]
        public void CountedSearch_RejectsWrappedTableBase()
        {
            var bytes = CountedSearch16();
            bytes[4] = 0xF8;
            bytes[5] = 0xFF;
            bytes[22] = 0x30; // FFF8 + 30 wraps to the valid table at 0028.
            AssertNoDispatch(bytes);
        }

        [TestCase(1, 5, TestName = "CountedSearch_TruncatedTable")]
        [TestCase(1, 1, TestName = "CountedSearch_SingleIteration")]
        [TestCase(8, 0x0F, TestName = "CountedSearch_ClobberedCount")]
        [TestCase(0, 0xBA, TestName = "CountedSearch_NoInitialCount")]
        [TestCase(1, 0, TestName = "CountedSearch_ZeroCountWraps")]
        [TestCase(15, 1, TestName = "CountedSearch_WrongStride")]
        [TestCase(40, 0x28, TestName = "CountedSearch_TargetInsideTable")]
        [TestCase(45, 0x70, TestName = "CountedSearch_InvalidLastTarget")]
        [TestCase(8, 0x1F, TestName = "CountedSearch_ClobberedPointer")]
        public void CountedSearch_RejectsUnprovenDispatch(int offset, byte value)
        {
            var bytes = CountedSearch16();
            bytes[offset] = value;
            AssertNoDispatch(bytes);
        }

        private void AssertNoDispatch(byte[] bytes)
        {
            BuildTest16(m => m.Db(bytes));
            var proc = program.Procedures.Values[0];
            Assert.That(proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>(), Is.Empty);
        }

        [Test]
        public void Scanx86NestedProcedures()
        {
            BuildTest16(m =>
            {
                m.Mov(m.ax, 3);
                m.Push(m.ax);
                m.Call("p2");
                m.Mov(m.MemW(Registers.ds, RegisterStorage.None, 300), m.ax);
                m.Ret();

                m.Proc("p2");
                m.Add(m.ax, 2);
                m.Ret();
            });
        }

        [Test]
        public void Scanx86RepScasw()
        {
            BuildTest16(m =>
            {
                m.Rep();
                m.Scasw();
                m.Ret();
            });
            var sw = new StringWriter();
            program.Procedures.Values[0].Write(false, sw);
            var sExp = @"// fn0C00_0000
// Return size: 2
define fn0C00_0000
fn0C00_0000_entry:
	sp = fp
	Top = 0<i8>
	// succ:  l0C00_0000
l0C00_0000:
	branch cx == 0<16> l0C00_0002
	// succ:  l0C00_0000_1 l0C00_0002
l0C00_0000_1:
	SCZO = cond(ax - Mem0[es:di:word16])
	di = di + 2<i16>
	cx = cx - 1<16>
	branch Test(NE,Z) l0C00_0000
	// succ:  l0C00_0002 l0C00_0000
l0C00_0002:
	return
	// succ:  fn0C00_0000_exit
fn0C00_0000_exit:
";
            Assert.AreEqual(sExp, sw.ToString());
        }

        private void WriteProcedures(IList<Procedure> procs, StringWriter sw)
        {
            foreach (Procedure proc in procs)
            {
                proc.Write(false, false, false, sw);
                sw.WriteLine();
            }
        }
    }
}
