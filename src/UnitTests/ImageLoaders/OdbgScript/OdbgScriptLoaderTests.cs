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
using Reko.Arch.X86;
using Reko.Core;
using Reko.Core.Emulation;
using Reko.Core.Loading;
using Reko.Core.Memory;
using Reko.Core.Services;
using Reko.ImageLoaders.OdbgScript;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;

namespace Reko.UnitTests.ImageLoaders.OdbgScript
{
    [TestFixture]
    public class OdbgScriptLoaderTests
    {
        private Mock<OdbgScriptLoader> loader;
        private Mock<IPlatformEmulator> environment;
        private Program program;

        private void Given_Program(byte[] code, string script)
        {
            var services = new ServiceContainer();
            var arch = new X86ArchitectureReal(services, "x86-real-16", new Dictionary<string, object>());
            var address = Address.SegPtr(0x0800, 0);
            var map = new SegmentMap(address);
            map.AddSegment(new ByteMemoryArea(address, code), "code", AccessMode.ReadWriteExecute);
            environment = new Mock<IPlatformEmulator>();
            environment.Setup(e => e.InterceptedCalls).Returns(new Dictionary<Address, ExternalProcedure>());
            var platform = new Mock<IPlatform>();
            program = new Program(new ByteProgramMemory(map), arch, platform.Object);
            platform.Setup(p => p.CreateEmulator(program.Memory, program.ImportReferences)).Returns(environment.Object);
            program.EntryPoints.Add(address, ImageSymbol.Procedure(arch, address, state: arch.CreateProcessorState()));
            var inner = new Mock<ProgramImageLoader>(services, ImageLocation.FromUri("file:packed.exe"), code);
            inner.SetupGet(l => l.PreferredBaseAddress).Returns(address);
            inner.Setup(l => l.LoadProgram(address, null)).Returns(program);
            loader = new Mock<OdbgScriptLoader>(inner.Object) { CallBase = true };
            loader.Object.Argument = "test-unpacker.osc";
            loader.Setup(l => l.LoadScript(It.IsAny<IOdbgScriptHost>(), "test-unpacker.osc"))
                .Returns((IOdbgScriptHost host, string filename) =>
                {
                    using var parser = OllyScriptParser.FromString(host, Mock.Of<IFileSystemService>(), new(), script, ".");
                    return parser.ParseScript();
                });
        }

        [Test]
        public void OdbgLoader_EmulatorFailureIsReportedWithCause()
        {
            Given_Program(new byte[] { 0x0F, 0x0B }, "run\n"); // UD2 is unsupported by the emulator.

            var ex = Assert.Throws<InvalidOperationException>(() => loader.Object.LoadProgram(null, null));

            StringAssert.Contains("test-unpacker.osc", ex.Message);
            StringAssert.Contains("0800:0000", ex.Message);
            Assert.IsInstanceOf<NotImplementedException>(ex.InnerException);
            environment.Verify(e => e.TearDownStack(null), Times.Once);
        }

        [Test]
        public void OdbgLoader_StoppingWithoutEntryPointFails()
        {
            Given_Program(new byte[] { 0xF4 }, "run\n"); // HLT stops normally, but unpacking is incomplete.

            var ex = Assert.Throws<InvalidOperationException>(() => loader.Object.LoadProgram(null, null));

            StringAssert.Contains("without establishing the original entry point", ex.Message);
            environment.Verify(e => e.TearDownStack(null), Times.Once);
        }

        [Test]
        public void OdbgLoader_ScriptLoadFailureCleansUpStack()
        {
            Given_Program(new byte[] { 0xF4 }, "run\n");
            var failure = new InvalidOperationException("Cannot load unpacking script.");
            loader.Setup(l => l.LoadScript(It.IsAny<IOdbgScriptHost>(), "test-unpacker.osc")).Throws(failure);

            Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => loader.Object.LoadProgram(null, null)));
            environment.Verify(e => e.TearDownStack(null), Times.Once);
        }

        [Test]
        public void OdbgLoader_SuccessPublishesOriginalEntryPoint()
        {
            Given_Program(new byte[] { 0xF4 }, "dpe \"ignored\",0800:0000\nret\n");

            var result = loader.Object.LoadProgram(null, null);

            Assert.AreSame(program, result);
            Assert.IsTrue(result.EntryPoints.ContainsKey(Address.SegPtr(0x0800, 0)));
            environment.Verify(e => e.TearDownStack(null), Times.Once);
        }
    }
}
