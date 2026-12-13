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

using Reko.Core;
using Reko.Core.Memory;
using Reko.Core.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace Reko.Scanning
{
    /// <summary>
    /// Given a program, returns all addresses within the program that
    /// <i>appear</i> to be strings.
    /// </summary>
    public class StringFinder
    {
        private readonly Program program;

        /// <summary>
        /// Creates an instance of the <see cref="StringFinder"/> class.
        /// </summary>
        /// <param name="program">Program being searched.</param>
        public StringFinder(Program program)
        {
            this.program = program;
        }

        /// <summary>
        /// Find all strings matching the provided <see cref="StringFinderCriteria"/>.
        /// </summary>
        /// <param name="criteria">Criteria the strings have to match.</param>
        /// <returns>A sequence of <see cref="AddressSearchHit"/>s.</returns>
        public IEnumerable<AddressSearchHit> FindStrings(StringFinderCriteria criteria)
        {
            foreach (var rdr in GenerateReaders(program, criteria))
            {
                Address? addrStartRun = null;
                int cValid = 0;
                var charType = (PrimitiveType)criteria.StringType.ElementType;
                while (rdr.TryRead(charType, out var c))
                {
                    var ch = (char)c.ToInt32();
                    if (!IsValid(ch))
                    {
                        if (ch == 0 && cValid >= criteria.MinimumLength)
                        {
                            yield return new AddressSearchHit(program, addrStartRun!.Value, cValid * (int)charType.Size);
                        }
                        addrStartRun = null;
                        cValid = 0;
                    }
                    else
                    {
                        if (addrStartRun is null)
                            addrStartRun = rdr.Address - charType.Size;
                        ++cValid;
                    }
                }
            }
        }

        private IEnumerable<EndianImageReader> GenerateReaders(Program program, StringFinderCriteria criteria)
        {
            if (criteria.Areas is null || criteria.Areas.Count == 0)
            {
                foreach (var segment in program.SegmentMap.Segments.Values)
                {
                    if (segment.MemoryArea is not ByteMemoryArea mem)
                        continue; //$TODO: what to do with odd archs?
                    Address segEnd = Address.Min(
                        segment.Address + segment.Size,
                        segment.MemoryArea.BaseAddress + mem.Bytes.Length);
                    var rdr = criteria.CreateReader(mem, segment.Address, segment.Size);
                    yield return rdr;
                }
            }
            else
            {
                foreach (var area in criteria.Areas)
                {
                    if (area.Program.SegmentMap.TryFindSegment(area.Address, out var segment) &&
                        segment.MemoryArea is ByteMemoryArea mem)
                    {
                        var rdr = criteria.CreateReader(mem, area.Address, area.Length);
                        yield return rdr;
                    }
                }
            }
        }

        /// <summary>
        /// Determines whether a byte is a likely ASCII string character.
        /// </summary>
        /// <param name="ch">Character to test.</param>
        /// <returns>True if the string character is likely ASCII; false otherwise.
        /// </returns>
        //$TODO: This assumes only ASCII values are valid.
        // How to deal with Swedish? Cyrillic? Chinese?
        // Added common escaped characters for C strings.
        public static bool IsValid(char ch)
        {
            return ((ch >= ' ' && ch <= '~') || ( ch >= '\a' && ch <= '\r'));
        }
    }

    /// <summary>
    /// The character encodings of a string search, as offered by the Find
    /// strings dialog.
    /// </summary>
    public enum StringCharacterType
    {
        /// <summary>8-bit characters, e.g. ASCII or UTF-8.</summary>
        Ascii,
        /// <summary>16-bit little-endian characters, e.g. UTF-16LE.</summary>
        Utf16LittleEndian,
        /// <summary>16-bit big-endian characters, e.g. UTF-16BE.</summary>
        Utf16BigEndian,
    }

    /// <summary>
    /// The string layouts of a string search, as offered by the Find strings dialog.
    /// </summary>
    public enum StringLayout
    {
        /// <summary>C-style, NUL-delimited strings.</summary>
        NullTerminated,
        /// <summary>Strings with an 8-bit size prefix.</summary>
        BytePrefixed,
        /// <summary>Strings with a 16-bit size prefix.</summary>
        UInt16Prefixed,
        /// <summary>Strings with a 32-bit size prefix.</summary>
        UInt32Prefixed,
    }

    /// <summary>
    /// Criteria used to find strings.
    /// </summary>
    /// <param name="StringType">String type.</param>
    /// <param name="Encoding">Text encoding to use.</param>
    /// <param name="MinimumLength">Minimum string length.</param>
    /// <param name="Areas">Places to search in.</param>
    /// <param name="CreateReader">Function that creates an appropriate
    /// <see cref="EndianImageReader"/>.</param>
    public record StringFinderCriteria(
        StringType StringType,
        Encoding Encoding,
        int MinimumLength,
        List<SearchArea>? Areas, // Optional search areas; null means search entire program image.
        Func<ByteMemoryArea, Address, long, EndianImageReader> CreateReader);

    /// <summary>
    /// Builds <see cref="StringFinderCriteria"/> from the choices of the Find strings dialog.
    /// </summary>
    public static class StringFinderCriteriaFactory
    {
        /// <summary>
        /// Creates the criteria for strings of <paramref name="characterType"/> characters laid out
        /// as <paramref name="layout"/>, at least <paramref name="minimumLength"/> characters long,
        /// in <paramref name="areas"/> or, if null or empty, the entire program image.
        /// </summary>
        public static StringFinderCriteria Create(
            StringCharacterType characterType,
            StringLayout layout,
            int minimumLength,
            List<SearchArea>? areas)
        {
            Encoding encoding;
            PrimitiveType charType;
            Func<ByteMemoryArea, Address, long, EndianImageReader> rdrCreator;
            switch (characterType)
            {
            default:
                encoding = Encoding.ASCII;
                charType = PrimitiveType.Char;
                rdrCreator = (m, a, b) => new LeImageReader(m, a, b);
                break;
            case StringCharacterType.Utf16LittleEndian:
                encoding = Encoding.GetEncoding("utf-16LE");
                charType = PrimitiveType.WChar;
                rdrCreator = (m, a, b) => new LeImageReader(m, a, b);
                break;
            case StringCharacterType.Utf16BigEndian:
                encoding = Encoding.GetEncoding("utf-16BE");
                charType = PrimitiveType.WChar;
                rdrCreator = (m, a, b) => new BeImageReader(m, a, b);
                break;
            }
            var stringType = layout switch
            {
                StringLayout.BytePrefixed => StringType.LengthPrefixedStringType(charType, PrimitiveType.Byte),
                StringLayout.UInt16Prefixed => StringType.LengthPrefixedStringType(charType, PrimitiveType.UInt16),
                StringLayout.UInt32Prefixed => StringType.LengthPrefixedStringType(charType, PrimitiveType.UInt32),
                _ => StringType.NullTerminated(charType),
            };
            return new StringFinderCriteria(
                StringType: stringType,
                Encoding: encoding,
                MinimumLength: minimumLength,
                Areas: areas is { Count: > 0 } ? areas : null,
                CreateReader: rdrCreator);
        }
    }
}
