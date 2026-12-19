using Reko.Core;
using Reko.Core.Code;
using Reko.Core.Expressions;
using Reko.Core.Memory;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Reko.Signatures;

/// <summary>
/// FLIRT modules indexed by the first two bytes of their pattern. Matching only
/// names procedures already found by the scanner. It never imposes a prototype.
/// </summary>
public sealed partial class FlirtLibrary
{
    internal record struct Symbol(int Offset, string Name);
    internal record struct Literal(int Offset, byte Value);
    internal record Module(int Length, int PrefixSize, int CrcLength, ushort Crc,
        Literal[] Bytes, Symbol[] Names, Symbol[] References, bool Collision);

    // -1 for a leading wildcard, 0..255 for a single literal, 256+ for two.
    private readonly Dictionary<int, List<Module>> buckets = new();
    private readonly byte? processor;
    // Avoid tiny stubs and common short prologues, even if a file requests them.
    private const int MinimumEvidence = 8;

    internal FlirtLibrary(byte? processor) => this.processor = processor;

    internal int Recognized { get; private set; }

    internal static bool IsSignature(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".sig" or ".pat";

    /// <summary>Read a binary IDASGN tree or a text PAT file.</summary>
    public static FlirtLibrary Load(string path, byte[] data)
    {
        if (Path.GetExtension(path).Equals(".sig", StringComparison.OrdinalIgnoreCase))
            return FlirtReader.Read(data);
        if (!IsSignature(path)) throw new InvalidDataException("Expected a .pat or .sig file.");
        var library = new FlirtLibrary(null);
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8);
        int lineNumber = 0;
        while (reader.ReadLine() is string line)
        {
            ++lineNumber;
            line = line.Trim();
            if (line == "---") break;
            if (line.Length > 1_048_576) throw new InvalidDataException($"PAT line {lineNumber} is too long.");
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            try
            {
                library.Add(ParsePattern(line));
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or InvalidDataException)
            {
                throw new InvalidDataException($"Invalid PAT record at line {lineNumber}.", ex);
            }
        }
        if (lineNumber == 0) throw new InvalidDataException("Empty PAT file.");
        return library;
    }

    private static Module ParsePattern(string line)
    {
        static int Hex(ReadOnlySpan<char> value) =>
            int.Parse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var parts = line.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6 || parts[0].Length != 64 || parts[1].Length != 2 || parts[2].Length != 4)
            throw new InvalidDataException();
        int crcLength = Hex(parts[1]);
        var bytes = new List<Literal>();
        void Pattern(string pattern, int start)
        {
            if (pattern.Length % 2 != 0) throw new InvalidDataException();
            for (int i = 0; i < pattern.Length; i += 2)
            {
                var pair = pattern.AsSpan(i, 2);
                if (!pair.SequenceEqual(".."))
                    bytes.Add(new(start + i / 2, (byte) Hex(pair)));
            }
        }
        Pattern(parts[0], 0);
        var names = new List<Symbol>();
        var references = new List<Symbol>();
        int p = 4;
        while (p < parts.Length && parts[p][0] is ':' or '^')
        {
            string tag = parts[p++];
            if (p == parts.Length) throw new InvalidDataException();
            bool local = tag.EndsWith('@');
            int offset = Hex(tag.AsSpan(1, tag.Length - (local ? 2 : 1)));
            if (offset < 0 || (local && tag[0] != ':')) throw new InvalidDataException();
            string name = parts[p++];
            if (!local)
                (tag[0] == ':' ? names : references).Add(new(offset, name));
        }
        if (p == 4) throw new InvalidDataException();
        if (p < parts.Length) Pattern(parts[p++], 32 + crcLength);
        if (p != parts.Length) throw new InvalidDataException();
        return new(Hex(parts[3]), 32, crcLength, (ushort) Hex(parts[2]),
            bytes.ToArray(), names.ToArray(), references.ToArray(), false);
    }

    internal void Add(Module module)
    {
        if (module.Length <= 0 || module.Bytes.Length == 0 || module.Names.Length == 0 ||
            module.Bytes.Length + module.CrcLength < MinimumEvidence ||
            module.Bytes.Any(b => (uint)b.Offset >= module.Length) ||
            (module.CrcLength != 0 && module.PrefixSize + module.CrcLength > module.Length))
            return;
        int key = -1;
        if (module.Bytes[0].Offset == 0)
        {
            key = module.Bytes[0].Value;
            if (module.Bytes.Length > 1 && module.Bytes[1].Offset == 1)
                key = 256 + key * 256 + module.Bytes[1].Value;
        }
        if (!buckets.TryGetValue(key, out var bucket))
            buckets.Add(key, bucket = new());
        bucket.Add(module);
    }

    private static ushort Checksum(ReadOnlySpan<byte> bytes)
    {
        int crc = 0xFFFF;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int i = 0; i < 8; ++i)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0x8408 : 0);
        }
        return BinaryPrimitives.ReverseEndianness(unchecked((ushort) ~crc));
    }

    private void Find(int key, ReadOnlySpan<byte> data, List<(FlirtLibrary, Module)> matches)
    {
        if (!buckets.TryGetValue(key, out var candidates)) return;
        foreach (var m in candidates)
        {
            if (data.Length < m.Length) continue;
            bool match = true;
            foreach (var b in m.Bytes)
            {
                if (data[b.Offset] != b.Value)
                {
                    match = false;
                    break;
                }
            }
            if (match && (m.CrcLength == 0 ||
                Checksum(data.Slice(m.PrefixSize, m.CrcLength)) == m.Crc))
                matches.Add((this, m));
        }
    }

    internal bool Supports(string arch) => processor switch
    {
        null => true,
        0 => arch.StartsWith("x86", StringComparison.OrdinalIgnoreCase),
        12 => arch.StartsWith("mips", StringComparison.OrdinalIgnoreCase),
        13 => arch.StartsWith("arm", StringComparison.OrdinalIgnoreCase) || arch.StartsWith("aarch64", StringComparison.OrdinalIgnoreCase),
        15 => arch.StartsWith("ppc", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    /// <summary>Resolve all libraries together so that file order cannot break ties.</summary>
    public static int Recognize(Program program, IEnumerable<FlirtLibrary> libraries)
    {
        var applicable = libraries.Where(l => l.Supports(program.Architecture.Name)).ToArray();
        if (applicable.Length == 0) return 0;
        var candidates = new List<(Procedure Target, string Name, Requirement[] Requirements, FlirtLibrary Library)>();
        var matches = new List<(FlirtLibrary, Module)>();
        foreach (var (address, procedure) in program.Procedures)
        {
            if (!program.SegmentMap.TryFindSegment(address, out var segment) ||
                segment.MemoryArea is not ByteMemoryArea area)
                continue;
            long offset = address - area.BaseAddress;
            long length = Math.Min(area.Bytes.Length - offset, segment.ContentSize - (address - segment.Address));
            if (offset < 0 || length < MinimumEvidence) continue;
            var data = area.Bytes.AsSpan((int)offset, (int)length);
            matches.Clear();
            foreach (var library in applicable)
            {
                library.Find(-1, data, matches);
                library.Find(data[0], data, matches);
                library.Find(256 + data[0] * 256 + data[1], data, matches);
            }
            foreach (var (library, m) in matches)
            {
                var requirements = m.References.Select(r => new Requirement(
                    r.Offset < m.Length ? FindCall(program, procedure, address + r.Offset) : null,
                    r.Name)).ToArray();
                foreach (var symbol in m.Names)
                {
                    if ((uint) symbol.Offset >= m.Length) continue;
                    var entry = address + symbol.Offset;
                    if (!program.Procedures.TryGetValue(entry, out var target) ||
                        target.Name != program.NamingPolicy.ProcedureName(entry) ||
                        program.User.Procedures.ContainsKey(entry))
                        continue;
                    string name = m.Collision || symbol.Name == "?" ? "" : symbol.Name;
                    candidates.Add((target, name, requirements, library));
                }
            }
        }

        // A caller can depend on the name recovered for its callee. Resolve in
        // rounds, keeping unresolved alternatives as blockers. Cycles stay unnamed.
        var used = program.Procedures.Values.Select(proc => proc.Name).ToHashSet();
        int count = 0;
        for (int round = 0; round < 32 && candidates.Count != 0; ++round)
        {
            var proposals = new Dictionary<Procedure, string>();
            var sources = new HashSet<(Procedure, FlirtLibrary)>();
            foreach (var (target, name, requirements, library) in candidates)
            {
                bool pending = false;
                bool rejected = false;
                foreach (var (callee, expected) in requirements)
                {
                    if (callee is null || callee is Procedure proc &&
                        proc.Name == program.NamingPolicy.ProcedureName(proc.EntryAddress))
                        pending = true;
                    else if (callee.Name != expected)
                        rejected = true;
                }
                if (rejected) continue;
                if (!pending) sources.Add((target, library));
                if (pending || proposals.TryGetValue(target, out var prior) && prior != name)
                    proposals[target] = "";
                else
                    proposals[target] = name;
            }
            int before = count;
            foreach (var group in proposals.Where(pair => pair.Value.Length != 0).GroupBy(pair => pair.Value))
            {
                if (group.Count() != 1 || !used.Add(group.Key)) continue;
                group.Single().Key.Name = group.Key;
                ++count;
            }
            if (before == count) break;
            foreach (var (target, library) in sources)
                if (target.Name == proposals[target]) ++library.Recognized;
            candidates.RemoveAll(c => c.Target.Name != program.NamingPolicy.ProcedureName(c.Target.EntryAddress));
        }
        return count;
    }

    private record struct Requirement(ProcedureBase? Callee, string Name);

    // FLIRT records the byte offset of the operand, not necessarily the opcode.
    private static ProcedureBase? FindCall(Program program, Procedure procedure, Address reference)
    {
        foreach (var stm in procedure.Statements)
        {
            if (stm.Address > reference || reference - stm.Address >= 16 ||
                stm.Instruction is not CallInstruction
                { Callee: ProcedureConstant callee })
                continue;
            var instruction = program.CreateDisassembler(procedure.Architecture, stm.Address).FirstOrDefault();
            if (instruction is not null && reference - stm.Address < instruction.Length)
                return callee.Procedure;
        }
        return null;
    }
}
