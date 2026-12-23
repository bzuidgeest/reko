using System.Buffers.Binary;
using NUnit.Framework;
using Reko.Modern.Host;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    [Test]
    public async Task ZeroFilledDosSegmentAndEmptySegmentOpenInMemoryViews()
    {
        // Two MZ relocations point 64 KiB into the shared image and just past its last byte.
        const int header = 48;
        var image = new byte[130 * 512];
        void Word(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), value);
        Word(0, 0x5A4D);
        Word(4, 130);
        Word(6, 2);
        Word(8, header / 16);
        Word(24, 28);
        Word(28, 2);
        Word(32, 4);
        image[header] = 0xC3;
        Word(header + 2, 0x1000);
        Word(header + 4, (ushort)((image.Length - header) / 16));
        var path = Path.Combine(directory, "zero-segment.exe");
        await File.WriteAllBytesAsync(path, image);
        await using var host = new SessionManager(runtime!, Path.Combine(directory, "dos-memory"));
        var session = await host.OpenAsync(path);
        var id = session.Programs.Single().Id;
        var regions = await host.GetMemoryMapAsync(new(session.Id, id));
        var data = regions[^2];
        var empty = regions[^1];
        Assert.That(data.Length, Is.EqualTo(image.Length - header - 65536));
        Assert.That(empty.Length, Is.Zero);
        foreach (var region in new[] { data, empty })
        {
            var memory = await host.ReadMemoryAsync(new(session.Id, id, region.Address, 1024));
            Assert.That(memory.Bytes.Length, Is.EqualTo(region.Length));
            Assert.That(memory.Bytes, Is.All.Zero);
            var code = await host.GetDisassemblyAsync(new(session.Id, id, region.Address, 1));
            Assert.That(code.Items.Count, Is.EqualTo(region.Length == 0 ? 0 : 1));
            foreach (var visualizer in SessionManager.GetVisualizers())
            {
                var picture = await host.VisualizeAsync(new(session.Id, id, visualizer.Id, region.Address, 4096));
                Assert.That(picture.Colors.Length, Is.EqualTo(region.Length));
                Assert.That(picture.NextAddress, Is.Null);
            }
        }
        Assert.ThrowsAsync<RequestException>(() => host.ReadMemoryAsync(new(session.Id, id, empty.Address, Offset: 1)));
    }
}
