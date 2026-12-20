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

using Moq;
using NUnit.Framework;
using Reko.Analysis;
using Reko.Arch.X86;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Expressions;
using Reko.Core.Services;
using Reko.Core.Types;
using Reko.Environments.Msdos;
using System.Collections.Generic;
using System.ComponentModel.Design;

namespace Reko.UnitTests.Environments.Msdos
{
    [TestFixture]
    public class MsDosPlatformTests
    {
        private ServiceContainer sc;
        private X86ArchitectureReal arch;
        private MsdosPlatform platform;
        private Procedure proc;

        [SetUp]
        public void Setup()
        {
            var cfgSvc = new Mock<IConfigurationService>();
            var tlSvc = new Mock<ITypeLibraryLoaderService>();
            var env = new Mock<PlatformDefinition>();
            env.Setup(e => e.TypeLibraries).Returns(new List<TypeLibraryDefinition>());
            env.Setup(e => e.CharacteristicsLibraries).Returns(new List<TypeLibraryDefinition>());
            cfgSvc.Setup(c => c.GetEnvironment("ms-dos")).Returns(env.Object);
            sc = new ServiceContainer();
            sc.AddService<IFileSystemService>(new FileSystemService());
            sc.AddService<IConfigurationService>(cfgSvc.Object);
            sc.AddService<ITypeLibraryLoaderService>(tlSvc.Object);
        }

        private void Given_MsdosPlatform()
        {
            this.arch = new X86ArchitectureReal(sc, "x86-real-16", new Dictionary<string, object>());
            this.platform = new MsdosPlatform(sc, arch);
        }

        [TestCase(0, 0x41A, 2, "biosData.keyboardBufferHead")]
        [TestCase(0x40, 0x1A, 2, "biosData.keyboardBufferHead")]
        [TestCase(0x40, 0x20, 2, "biosData.keyboardBuffer[")]
        [TestCase(0x40, 0x04, 2, "biosData.serialPortBase[")]
        [TestCase(0x40, 0x49, 1, "biosData.videoMode")]
        [TestCase(0x40, 0x6C, 4, "biosData.timerTicks")]
        [TestCase(0x40, 0x6E, 2, "biosData.timerTicks")]
        [TestCase(0x40, 0x75, 1, "biosData.hardDiskCount")]
        [TestCase(0x40, 0x98, 4, "biosData.rtcWaitFlagAddress")]
        [TestCase(0x40, 0xCC, 1, "biosData.convertibleNmiScanCodes[")]
        [TestCase(0x50, 0, 1, "dosData.printScreenStatus")]
        [TestCase(0xA000, 0xFFFF, 1, "egaVgaMemory[")]
        [TestCase(0xB000, 0, 2, "monochromeVideoMemory")]
        [TestCase(0xB800, 3, 2, "colorVideoMemory")]
        [TestCase(0xBFFF, 15, 1, "colorVideoMemory[")]
        [TestCase(0xC000, 0, 2, "videoBiosHeader.signature")]
        [TestCase(0xC000, 2, 1, "videoBiosHeader.sizeIn512ByteBlocks")]
        [TestCase(0xC000, 3, 1, "videoBiosWindow[")]
        [TestCase(0xF000, 0xFE6D, 1, "biosGraphicsFont8x8[")]
        [TestCase(0xF000, 0x100, 8, "systemBiosWindow")]
        [TestCase(0xFFFF, 5, 1, "biosIdentification.releaseDate[")]
        [TestCase(0xF000, 0xFFFE, 1, "biosIdentification.machineModel")]
        public void Msdos_SystemMemory(int segment, int offset, int width, string expected)
        {
            Given_MsdosPlatform();
            var addr = Address.SegPtr((ushort) segment, (uint) offset);
            var access = ((IPlatformMemory) platform).ResolveMemoryAccess(addr, width);
            Assert.That(access, Is.Not.Null);
            Assert.That(access.DataType.Size, Is.EqualTo(width));
            Assert.That(access.ToString(), Does.Contain(expected));
        }

        [Test]
        public void Msdos_InterruptVectors()
        {
            Given_MsdosPlatform();
            var memory = (IPlatformMemory) platform;
            for (uint i = 0; i < 256; ++i)
            {
                var addr = Address.SegPtr(0, i * 4);
                var vector = memory.ResolveMemoryAccess(addr, 4);
                Assert.That(vector.DataType, Is.EqualTo(PrimitiveType.SegPtr32));
                Assert.That(vector.ToString(), Does.StartWith($"interruptVectors.int{i:X2}"));
                var name = vector.ToString().Replace(".address", "");
                Assert.That(memory.ResolveMemoryAccess(addr, 2).ToString(), Is.EqualTo(name + ".parts.offset"));
                Assert.That(memory.ResolveMemoryAccess(addr + 2, 2).ToString(), Is.EqualTo(name + ".parts.segment"));
            }
        }

        [TestCase(0, 3, 2)]
        [TestCase(0x40, 0x15, 1)]
        [TestCase(0x40, 0x49, 2)]
        [TestCase(0x40, 0x6C, 3)]
        [TestCase(0x1234, 5, 1)]
        [TestCase(0xA001, 0xFFFF, 2)]
        [TestCase(0xB800, 0x7FFF, 2)]
        [TestCase(0xC800, 0, 1)]
        [TestCase(0xE000, 0, 1)]
        [TestCase(0xFFFF, 0x10, 1)]
        public void Msdos_UnknownOrCrossingAccess(int segment, int offset, int width)
        {
            Given_MsdosPlatform();
            var addr = Address.SegPtr((ushort) segment, (uint) offset);
            Assert.That(((IPlatformMemory) platform).ResolveMemoryAccess(addr, width), Is.Null);
        }

        [Test]
        public void Msdos_OnlyRealModeAddresses()
        {
            Given_MsdosPlatform();
            var memory = (IPlatformMemory) platform;
            Assert.That(memory.ResolveMemoryAccess(Address.Ptr32(0x41A), 2), Is.Null);
            Assert.That(memory.ResolveMemoryAccess(Address.ProtectedSegPtr(0x40, 0x1A), 2), Is.Null);
        }

        private void Given_Procedure()
        {
            this.proc = Procedure.Create(arch, Address.Ptr32(0x1000), arch.CreateFrame());
        }

        [Test]
        public void MspRealModeServices()
        {
            Given_MsdosPlatform();

            var state = arch.CreateProcessorState();
            state.SetRegister(Registers.ah, Constant.Byte(0x3E));
            SystemService svc = platform.FindService(0x21, state, null);
            Assert.AreEqual("msdos_close_file", svc.Name);
            Assert.AreEqual(1, svc.Signature.Parameters.Length);
            Assert.IsFalse(svc.Characteristics.Terminates, "close() shouldn't terminate program");

            state.SetRegister(Registers.ah, Constant.Byte(0x4C));
            svc = platform.FindService(0x21, state, null);
            Assert.AreEqual("msdos_terminate", svc.Name);
            Assert.AreEqual(1, svc.Signature.Parameters.Length);
            Assert.IsTrue(svc.Characteristics.Terminates, "terminate() should terminate program");

            state.SetRegister(Registers.ah, Constant.Byte(0x2F));
            svc = platform.FindService(0x21, state, null);
            Assert.AreEqual("msdos_get_disk_transfer_area_address", svc.Name);
            Assert.AreEqual(0, svc.Signature.Parameters.Length);
            SequenceStorage seq = (SequenceStorage)svc.Signature.ReturnValue.Storage;
            Assert.AreEqual("es", seq.Elements[0].Name);
            Assert.AreEqual("bx", seq.Elements[1].Name);
        }

        [Test]
        public void Msp_cdecl_call()
        {
            Given_MsdosPlatform();
            Given_Procedure();
            var ax = proc.Frame.EnsureRegister(Registers.ax);
            var arg06 = proc.Frame.EnsureStackArgument(6, PrimitiveType.Word16);
            var sb = new SignatureBuilder(proc.Frame, arch);
            sb.AddOutParam(ax);
            sb.AddInParam(arg06);
            var sig = sb.BuildSignature();
            sig.ReturnAddressOnStack = 4;
            sig.StackDelta = 0;
            var cc = platform.DetermineCallingConvention(sig, null);
            Assert.AreEqual("__cdecl", cc.Name);
        }

        [Test]
        public void Msp_cdecl_long_return_value()
        {
            Given_MsdosPlatform();
            Given_Procedure();
            var dx_ax = proc.Frame.EnsureSequence(PrimitiveType.Word32, Registers.dx, Registers.ax);
            var arg06 = proc.Frame.EnsureStackArgument(6, PrimitiveType.Word16);
            var sb = new SignatureBuilder(proc.Frame, arch);
            sb.AddOutParam(dx_ax);
            sb.AddInParam(arg06);
            var sig = sb.BuildSignature();
            sig.ReturnAddressOnStack = 4;
            sig.StackDelta = 0;
            var cc = platform.DetermineCallingConvention(sig, null);
            Assert.AreEqual("__cdecl", cc.Name);
        }
    }
}
