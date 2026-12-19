using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using static Reko.Signatures.FlirtLibrary;

namespace Reko.Signatures;

// The IDASGN header is little endian. Tree integers and CRCs are big endian.
internal sealed class FlirtReader(BinaryReader input, byte version, int width, FlirtLibrary library)
{
    private readonly List<Literal> prefix = new();
    private int budget = 64_000_000;

    public static FlirtLibrary Read(byte[] data)
    {
        using var file = new MemoryStream(data);
        using var header = new BinaryReader(file);
        if (!header.ReadBytes(6).AsSpan().SequenceEqual("IDASGN"u8))
            throw new InvalidDataException("Expected an IDASGN signature file.");
        byte version = header.ReadByte();
        if (version is < 5 or > 10)
            throw new InvalidDataException($"Unsupported IDASGN version {version}.");
        var library = new FlirtLibrary(header.ReadByte());
        file.Position = 16;
        bool compressed = (header.ReadUInt16() & 0x10) != 0;
        file.Position = 34;
        int nameLength = header.ReadByte();
        file.Position += version >= 6 ? 6 : 2;
        int width = version >= 8 ? header.ReadUInt16() : 32;
        if (width is < 1 or > 256) throw new InvalidDataException("Invalid SIG prefix length.");
        file.Position += nameLength + (version >= 10 ? 2 : 0);
        using var inflated = compressed ? new ZLibStream(file, CompressionMode.Decompress) : null;
        using var tree = new BinaryReader((Stream?) inflated ?? file);
        var reader = new FlirtReader(tree, version, width, library);
        reader.Node(0);
        if (tree.BaseStream.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing SIG data.");
        return library;
    }

    private int Byte() => input.ReadByte();
    private int Pair() => Byte() << 8 | Byte();

    private int Small()
    {
        int b = Byte();
        return b < 128 ? b : ((b & 127) << 8) | Byte();
    }

    private uint Large()
    {
        int b = Byte();
        if (b < 128) return (uint)b;
        if (b < 192) return (uint)((b & 63) << 8 | Byte());
        int high = b < 224 ? (b & 31) << 8 | Byte() : Pair();
        return (uint)high << 16 | (uint)Pair();
    }

    private int Number() => version < 9 ? Small() : checked((int)Large());

    private void Limit(int size)
    {
        if (size > budget) throw new InvalidDataException("SIG tree too large.");
        budget -= size;
    }

    private void Node(int depth)
    {
        int children = Small();
        if (children == 0)
        {
            Leaf();
            return;
        }
        for (int i = 0; i < children; ++i)
        {
            int length = version >= 10 ? Small() : Byte();
            if (length is < 1 or > 64 || depth + length > width)
                throw new InvalidDataException("Invalid SIG edge length.");
            Limit(length);
            ulong mask = length <= 15 ? (ulong)Small() :
                length <= 32 ? Large() : ((ulong)Large() << 32) | Large();
            if (length < 64 && mask >> length != 0)
                throw new InvalidDataException("Invalid SIG wildcard mask.");
            int mark = prefix.Count;
            for (int j = 0; j < length; j++)
            {
                if ((mask & (1UL << (length - j - 1))) == 0)
                    prefix.Add(new(depth + j, input.ReadByte()));
            }
            Node(depth + length);
            prefix.RemoveRange(mark, prefix.Count - mark);
        }
    }

    [Flags]
    private enum Flags { NextName = 1, Tail = 2, References = 4, SameCrc = 8, NextCrc = 16 }

    private int Count() => version < 8 ? 1 : Number();

    private void Leaf()
    {
        Flags flags;
        do
        {
            int crcLength = Byte();
            ushort crc = (ushort)Pair();
            do
            {
                Limit(8 + prefix.Count);
                int length = Number();
                var names = new List<Symbol>();
                var references = new List<Symbol>();
                int offset = 0;
                bool collision = false;
                do
                {
                    Limit(4);
                    int delta = Number();
                    int b = Byte();
                    int attributes = 0;
                    if (b < 32)
                    {
                        attributes = b;
                        b = Byte();
                    }
                    offset = checked(offset + ((attributes & 16) != 0 ? -delta : delta));
                    collision |= (attributes & 8) != 0;
                    var name = new StringBuilder();
                    while (b >= 32)
                    {
                        if (name.Length >= 32767) throw new InvalidDataException("SIG name too long.");
                        Limit(1);
                        name.Append((char)b);
                        b = Byte();
                    }
                    if ((attributes & 2) == 0)
                        names.Add(new(offset, name.ToString()));
                    flags = (Flags)b;
                } while (flags.HasFlag(Flags.NextName));

                var literals = new List<Literal>(prefix);
                if (flags.HasFlag(Flags.Tail))
                {
                    int count = Count();
                    Limit(count);
                    for (int i = 0; i < count; ++i)
                        literals.Add(new(checked(width + crcLength + Number()), input.ReadByte()));
                }
                if (flags.HasFlag(Flags.References))
                {
                    int count = Count();
                    Limit(count);
                    for (int i = 0; i < count; ++i)
                    {
                        int position = Number();
                        int size = Byte();
                        if (size == 0) size = Small();
                        Limit(size);
                        var bytes = input.ReadBytes(size);
                        if (bytes.Length != size) throw new EndOfStreamException();
                        references.Add(new(position, Encoding.Latin1.GetString(bytes)));
                    }
                }
                library.Add(new(length, width, crcLength, crc, literals.ToArray(),
                    names.ToArray(), references.ToArray(), collision));
            } while (flags.HasFlag(Flags.SameCrc));
        } while (flags.HasFlag(Flags.NextCrc));
    }
}
