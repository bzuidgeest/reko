using Reko.Core;
using Reko.Core.Collections;
using Reko.Core.Loading;
using Reko.Core.Memory;
using Reko.Core.Types;
using Reko.Scanning;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Reko.Signatures;

public sealed partial class FlirtLibrary
{
    // Discovery is deliberately stricter than recognition at known procedure entries.
    // Index full literal patterns once, then walk executable bytes once per segment.
    internal static void Discover(Program program, IScanner scanner, IEnumerable<FlirtLibrary> libraries)
    {
        const int minimum = 16;
        var index = new Dictionary<uint, List<(byte[] Bytes, string Name)>>();
        foreach (var library in libraries.Where(l => l.Supports(program.Architecture.Name)))
        foreach (var m in library.buckets.Values.SelectMany(b => b))
        {
            if (m.Length < minimum || m.Bytes.Length != m.Length || m.Collision ||
                m.References.Length != 0 || m.Names is not [{ Offset: 0 }] ||
                m.Names[0].Name is "" or "?" || m.Bytes.Where((b, i) => b.Offset != i).Any())
                continue;
            var bytes = m.Bytes.Select(b => b.Value).ToArray();
            if (bytes.Distinct().Take(5).Count() < 5) continue;
            uint key = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (!index.TryGetValue(key, out var list)) index[key] = list = new();
            list.Add((bytes, m.Names[0].Name));
        }
        if (index.Count == 0) return;
        var hits = new Dictionary<string, (Address Entry, int Length)>();
        var ambiguous = new HashSet<string>();
        foreach (var segment in program.SegmentMap.Segments.Values)
        {
            if (!segment.IsExecutable || segment.MemoryArea is not ByteMemoryArea area) continue;
            long offset = segment.Address - area.BaseAddress;
            if (offset < 0 || offset >= area.Bytes.Length) continue;
            var data = area.Bytes.AsSpan((int)offset, (int)Math.Min(segment.ContentSize, area.Bytes.Length - offset));
            for (int i = 0; i <= data.Length - minimum; ++i)
            {
                if (!index.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(data[i..]), out var patterns)) continue;
                foreach (var (bytes, name) in patterns)
                {
                    if (!data[i..].StartsWith(bytes)) continue;
                    var entry = segment.Address + i;
                    if (hits.TryGetValue(name, out var previous) && previous.Entry != entry)
                        ambiguous.Add(name);
                    hits[name] = (entry, bytes.Length);
                }
            }
        }
        var entries = hits.Where(h => !ambiguous.Contains(h.Key)).OrderBy(h => h.Value.Entry).ToArray();
        for (int i = 0; i < entries.Length; i++)
        {
            var (entry, length) = entries[i].Value;
            if ((i > 0 && entry - entries[i - 1].Value.Entry < entries[i - 1].Value.Length) ||
                (i + 1 < entries.Length && entries[i + 1].Value.Entry - entry < length) ||
                program.Procedures.ContainsKey(entry) || program.User.Procedures.ContainsKey(entry) ||
                !program.ImageMap.TryFindItem(entry, out var item) || item is ImageMapBlock ||
                item.DataType is not UnknownType || entry - item.Address + length > item.Size)
                continue;
            scanner.ScanImageSymbol(ImageSymbol.Procedure(program.Architecture, entry), false);
        }
    }
}
