using NUnit.Framework;
using Reko.Arch.X86;
using Reko.Core;
using Reko.Core.Code;
using Reko.Core.Expressions;
using Reko.Core.Loading;
using Reko.Core.Memory;
using Reko.Signatures;
using Reko.UnitTests.Mocks;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Reko.UnitTests.Decompiler.Signatures;

[TestFixture]
public class FlirtTests
{
    private static readonly Address Start = Address.Ptr32(0x401000);
    private static readonly byte[] Bytes = Enumerable.Range(1, 32).Select(n => (byte)n)
        .Concat("123456789"u8.ToArray()).Concat(new byte[] { 0x42, 0xC3 }).ToArray();
    private const string Prefix = "01020304........090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F20";
    private const string Pat = Prefix + " 09 6E90 002B :0000 test_func ..C3";

    private static Program Image(byte[] data)
    {
        var sc = new ServiceContainer();
        var arch = new X86ArchitectureFlat32(sc, "x86-protected-32", new Dictionary<string, object>());
        var segment = new ImageSegment("text", new ByteMemoryArea(Start, data), AccessMode.ReadExecute);
        var image = new Program(new ByteProgramMemory(new SegmentMap(Start, segment)), arch, new FakePlatform(sc, arch));
        image.EnsureProcedure(arch, Start, null);
        return image;
    }

    private static FlirtLibrary Text(string pattern) =>
        FlirtLibrary.Load("test.PAT", Encoding.ASCII.GetBytes(pattern + "\r\n---\r\n"));

    [Test]
    public void PatIgnoresRelocationBytesAndChecksCrcAndFooter()
    {
        var library = Text(Pat);
        var data = Bytes.ToArray();
        data[4] ^= 0xFF;
        data[41] ^= 0xFF;
        var program = Image(data);
        Assert.That(FlirtLibrary.Recognize(program, [library]), Is.EqualTo(1));
        Assert.That(program.Procedures[Start].Name, Is.EqualTo("test_func"));
    }

    [Test]
    public void DosCodeMatchesAtNonzeroOffsetWithinSegment()
    {
        var sc = new ServiceContainer();
        var arch = new X86ArchitectureReal(sc, "x86-real-16", new Dictionary<string, object>());
        var address = Address.SegPtr(0x800, 0);
        var area = new ByteMemoryArea(address, [0x90, 0x90, 0x55, 0x8B, 0xEC, 0xE8, 2, 0, 0x33, 0xC0, 0x5D, 0xC3]);
        var segment = new ImageSegment("text", area, AccessMode.ReadExecute);
        var image = new Program(new ByteProgramMemory(new SegmentMap(address, segment)), arch, new FakePlatform(sc, arch));
        image.EnsureProcedure(arch, address + 2, null);
        var library = Text("558BECE8....33C05DC3".PadRight(64, '.') + " 00 0000 000A :0000 demo");
        Assert.That(FlirtLibrary.Recognize(image, [library]), Is.EqualTo(1));
        Assert.That(image.Procedures[address + 2].Name, Is.EqualTo("demo"));
    }

    [TestCase(0)]
    [TestCase(33)]
    [TestCase(42)]
    public void PatRejectsMismatch(int offset)
    {
        var data = Bytes.ToArray();
        data[offset] ^= 1;
        Assert.That(FlirtLibrary.Recognize(Image(data), [Text(Pat)]), Is.Zero);
    }

    [Test]
    public void DoesNotGuessThroughConflictsOrUnknownReferences()
    {
        var library = Text(Pat);
        Assert.That(FlirtLibrary.Recognize(Image(Bytes), [library, Text(Pat.Replace("test_func", "other"))]), Is.Zero);
        Assert.That(FlirtLibrary.Recognize(Image(Bytes), [Text(Pat.Replace("..C3", "^0004 other ..C3"))]), Is.Zero);
        Assert.That(FlirtLibrary.Recognize(Image(Bytes[..^1]), [library]), Is.Zero);
        Assert.That(FlirtLibrary.Recognize(Image(Bytes), [Text("01020304".PadRight(64, '.') + " 00 0000 0004 :0000 weak")]), Is.Zero);
    }

    [Test]
    public void PublicNamesOnlyApplyToExistingUnnamedProcedures()
    {
        var program = Image(Bytes);
        program.Procedures[Start].Name = "known";
        var arch = program.Architecture;
        program.EnsureProcedure(arch, Start + 8, null);
        program.EnsureProcedure(arch, Start + 16, null);
        program.User.Procedures[Start + 16] = new UserProcedure(Start + 16, "manual");
        var library = Text(Pat.Replace("..C3", ":0008 second :0010 third :0018 missing ..C3"));
        Assert.That(FlirtLibrary.Recognize(program, [library]), Is.EqualTo(1));
        Assert.That(program.Procedures[Start].Name, Is.EqualTo("known"));
        Assert.That(program.Procedures[Start + 8].Name, Is.EqualTo("second"));
        Assert.That(program.Procedures.Count, Is.EqualTo(3));
    }

    [Test]
    public void NamedCalleeResolvesCompetingReferencesInNextRound()
    {
        var program = Image(Convert.FromHexString("E80300000031C0C3554889E531C05DC3"));
        var arch = program.Architecture;
        var callee = program.EnsureProcedure(arch, Start + 8, null);
        program.Procedures[Start].EntryBlock.Statements.Add(Start,
            new CallInstruction(new ProcedureConstant(arch.PointerType, callee), new CallSite(4)));
        string caller = "E80300000031C0C3".PadRight(64, '.') + " 00 0000 0008 :0000 ";
        var library = Text(caller + "wrong ^0001 unrelated\n" +
            caller + "right ^0001 helper\n" + "554889E531C05DC3".PadRight(64, '.') + " 00 0000 0008 :0000 helper");
        Assert.That(FlirtLibrary.Recognize(program, [library]), Is.EqualTo(2));
        Assert.That(program.Procedures[Start].Name, Is.EqualTo("right"));
    }

    private static byte[] Sig(byte version, bool compress)
    {
        var header = new byte[version >= 10 ? 45 : version >= 8 ? 43 : version >= 6 ? 41 : 37];
        "IDASGN"u8.CopyTo(header);
        header[6] = version;
        header[16] = compress ? (byte)16 : (byte)0;
        if (version >= 8) header[41] = 32;
        using var file = new MemoryStream();
        file.Write(header);
        using (Stream stream = compress ? new ZLibStream(file, CompressionLevel.Fastest, true) : file)
        {
            // One common edge, then a second edge with the first four bytes masked.
            stream.Write([1, 4, 0, 1, 2, 3, 4, 1, 28, 0xCF, 0, 0, 0]);
            stream.Write(Bytes[8..32]);
            stream.Write([0, 9, 0x6E, 0x90, 43, 0]);
            stream.Write("binary_func"u8);
            stream.WriteByte(2);
            if (version >= 8) stream.WriteByte(1);
            stream.Write([1, 0xC3]);
        }
        return file.ToArray();
    }

    [TestCase(5, false)]
    [TestCase(7, false)]
    [TestCase(8, false)]
    [TestCase(9, false)]
    [TestCase(10, true)]
    public void ReadsBinarySignatureTree(byte version, bool compress)
    {
        var library = FlirtLibrary.Load("test.sig", Sig(version, compress));
        var program = Image(Bytes);
        Assert.That(FlirtLibrary.Recognize(program, [library]), Is.EqualTo(1));
        Assert.That(program.Procedures[Start].Name, Is.EqualTo("binary_func"));
        var data = Bytes.ToArray();
        data[^1] = 0;
        Assert.That(FlirtLibrary.Recognize(Image(data), [library]), Is.Zero);
    }

    [Test]
    public void RejectsWrongProcessorAndBadFiles()
    {
        var sig = Sig(10, false);
        sig[7] = 13;
        Assert.That(FlirtLibrary.Recognize(Image(Bytes), [FlirtLibrary.Load("test.sig", sig)]), Is.Zero);
        Assert.Throws<EndOfStreamException>(() => FlirtLibrary.Load("test.sig", sig[..^1]));
        sig[46] = 0;
        Assert.Throws<InvalidDataException>(() => FlirtLibrary.Load("test.sig", sig));
        Assert.Throws<InvalidDataException>(() => Text("bad pat"));
    }
}
