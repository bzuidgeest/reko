using NUnit.Framework;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    [Test]
    public async Task MemoryInitializationLoadsSegmentedDataRelativeToBinary()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "dos-tables")).FullName;
        var path = Path.Combine(folder, "table.raw");
        var script = Path.Combine(directory, "table.py");
        File.WriteAllBytes(path, [0xC3, 0, 0, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(folder, "table.bin"), [1, 2, 3, 4]);
        File.WriteAllText(script, """
            def initialize(program):
                assert program.path.endswith("table.raw")
                size = program.memory.load_file((0x0800, 1), "table.bin")
                assert size == 4

            reko.on.program_initializing_memory += initialize
            """);
        var session = await client.OpenRawAsync(path, new("x86-real-16", "ms-dos", "0800:0000", "0800:0000"));
        session = await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, true, session.Revision));
        var job = await client.WaitForJobAsync((await client.ScanAsync(session.Id)).Id);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var memory = await client.ReadMemoryAsync(new(session.Id, session.Programs.Single().Id, "0800:0000", 6));
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xC3, 1, 2, 3, 4, 0 }));
    }

    [Test]
    public async Task MemoryInitializationLoadsCodeBeforeScanning()
    {
        var path = Path.Combine(directory, "external-code.raw");
        var script = Path.Combine(directory, "initialize.py");
        byte[] image = [0xC3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        File.WriteAllBytes(path, image);
        // A header, CALL 00400008, RET and a trailing byte excluded by the slice.
        File.WriteAllBytes(Path.Combine(directory, "fragment.bin"), [0xFF, 0xE8, 3, 0, 0, 0, 0xC3, 0xFF]);
        File.WriteAllText(script, """
            def initialize(program):
                program.memory.load_file(0x400000, 'fragment.bin', offset=1, length=6)
                program.memory.write(0x400008, bytes([0xB8, 42, 0, 0, 0, 0xC3]))

            def check(program):
                assert program.memory[0x400000].byte == 0xE8
                assert program.memory[0x400008].byte == 0xB8

            reko.on.program_initializing_memory += initialize
            reko.on.program_decompiling += check
            """);
        var session = await client.OpenRawAsync(path, new("x86-protected-32", "elf-neutral", "00400000", "00400000"));
        session = await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, true, session.Revision));
        var job = await client.WaitForJobAsync((await client.ScanAsync(session.Id)).Id);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var page = await client.GetProceduresAsync(session.Id);
        Assert.That(page.Items.Select(p => p.Address), Does.Contain("00400008"));
        var memory = await client.ReadMemoryAsync(new(session.Id, session.Programs.Single().Id, "00400000", 14));
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xE8, 3, 0, 0, 0, 0xC3, 0, 0, 0xB8, 42, 0, 0, 0, 0xC3 }));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(image));
    }

    [TestCase("program.memory.load_file(0x400000, 'oversize.bin')")]
    [TestCase("program.memory.load_file(0x400000, 'oversize.bin', offset=3, length=2)")]
    [TestCase("program.memory.write(0x400001, bytes([1, 2]))")]
    public async Task MemoryInitializationRejectsInvalidRangesBeforeScanning(string statement)
    {
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.raw");
        var script = Path.ChangeExtension(path, ".py");
        File.WriteAllBytes(path, [0xC3, 0]);
        File.WriteAllBytes(Path.Combine(directory, "oversize.bin"), [1, 2, 3, 4]);
        File.WriteAllText(script, $"def initialize(program):\n    {statement}\nreko.on.program_initializing_memory += initialize\n");
        var session = await client.OpenRawAsync(path, new("x86-protected-32", "elf-neutral", "00400000", "00400000"));
        session = await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, true, session.Revision));
        var job = await client.WaitForJobAsync((await client.ScanAsync(session.Id)).Id);
        Assert.That(job.State, Is.EqualTo(JobState.Failed));
        var memory = await client.ReadMemoryAsync(new(session.Id, session.Programs.Single().Id, "00400000", 2));
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xC3, 0 }));
    }
}
