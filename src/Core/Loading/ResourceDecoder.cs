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

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Reko.Core.Loading
{
    /// <summary>
    /// The way a decoded resource is presented.
    /// </summary>
    public enum ResourcePreviewKind
    {
        /// <summary>Undecoded bytes; user interfaces show a hex dump.</summary>
        Binary,
        /// <summary>An image file in <see cref="ResourcePreview.Image"/>.</summary>
        Image,
        /// <summary>Text in <see cref="ResourcePreview.Text"/>.</summary>
        Text,
        /// <summary>Key/value pairs in <see cref="ResourcePreview.Entries"/>.</summary>
        Table,
        /// <summary>Audio, described by <see cref="ResourcePreview.Entries"/>.</summary>
        Audio,
    }

    /// <summary>
    /// One key/value pair of a decoded resource, such as a string table entry.
    /// </summary>
    /// <param name="Key">The key, such as a string ID or version field name.</param>
    /// <param name="Value">The value.</param>
    public sealed record ResourcePreviewEntry(string Key, string Value);

    /// <summary>
    /// A resource decoded for display.
    /// </summary>
    /// <param name="Kind">How to present the resource.</param>
    /// <param name="Description">A short description of the decoded format.</param>
    /// <param name="Image">The bytes of an image file (BMP, ICO, PNG, GIF or JPEG).</param>
    /// <param name="ImageFormat">The file extension of <paramref name="Image"/>.</param>
    /// <param name="Text">Decoded text, or an RC-style listing of menus and dialogs.</param>
    /// <param name="Entries">Decoded key/value pairs.</param>
    public sealed record ResourcePreview(
        ResourcePreviewKind Kind,
        string Description,
        byte[]? Image = null,
        string? ImageFormat = null,
        string? Text = null,
        IReadOnlyList<ResourcePreviewEntry>? Entries = null);

    /// <summary>
    /// Decodes program resources into images, text and tables, so that every
    /// user interface previews resources the same way.
    /// </summary>
    public static class ResourceDecoder
    {
        private const int MaximumText = 1 << 20;

        /// <summary>
        /// Decodes <paramref name="resource"/>; undecodable resources are reported as binary.
        /// </summary>
        public static ResourcePreview Decode(ProgramResourceInstance resource)
        {
            var bytes = resource.Bytes ?? [];
            if (bytes.Length == 0)
                return new ResourcePreview(ResourcePreviewKind.Binary, "Empty resource");
            try
            {
                return DecodeSignature(bytes) ?? DecodeType(resource, bytes)
                    ?? new ResourcePreview(ResourcePreviewKind.Binary, $"{resource.Type ?? "Unknown"} resource, {bytes.Length} bytes");
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException
                or DecoderFallbackException or FormatException or OverflowException)
            {
                return new ResourcePreview(ResourcePreviewKind.Binary, $"{resource.Type} resource could not be decoded: {ex.Message}");
            }
        }

        private static ResourcePreview? DecodeSignature(byte[] bytes)
        {
            static bool Starts(byte[] bytes, params byte[] prefix) =>
                bytes.Length >= prefix.Length && bytes.AsSpan(0, prefix.Length).SequenceEqual(prefix);
            if (Starts(bytes, (byte) 'B', (byte) 'M'))
                return Image(bytes, ".bmp", "Windows bitmap");
            if (Starts(bytes, 0x89, (byte) 'P', (byte) 'N', (byte) 'G'))
                return Image(bytes, ".png", "PNG image");
            if (Starts(bytes, (byte) 'G', (byte) 'I', (byte) 'F', (byte) '8'))
                return Image(bytes, ".gif", "GIF image");
            if (Starts(bytes, 0xFF, 0xD8, 0xFF))
                return Image(bytes, ".jpg", "JPEG image");
            if (bytes.Length >= 12 && Starts(bytes, (byte) 'R', (byte) 'I', (byte) 'F', (byte) 'F')
                && Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE")
                return Wave(bytes);
            return null;
        }

        private static ResourcePreview Image(byte[] bytes, string format, string description) =>
            new(ResourcePreviewKind.Image, description, bytes, format);

        private static ResourcePreview? DecodeType(ProgramResourceInstance resource, byte[] bytes)
        {
            switch (resource.Type)
            {
            case "ICON":
                return Icon(bytes, "Icon");
            case "CURSOR":
                return bytes.Length > 4 ? Icon(bytes[4..], "Cursor") : null;
            case "STRING":
                return StringTable(resource, bytes);
            case "VERSION":
                return VersionInfo(bytes);
            case "GROUP_ICON":
            case "GROUP_CURSOR":
                return IconGroup(bytes, resource.Type == "GROUP_CURSOR");
            case "MESSAGETABLE":
                return MessageTable(bytes);
            case "ACCELERATOR":
                return Accelerators(bytes);
            case "MENU":
                return Menu(bytes);
            case "DIALOG":
                return Dialog(bytes);
            case "MANIFEST":
            case "HTML":
            case "23":
                return Text(resource, bytes, resource.Type == "MANIFEST" ? "Manifest" : "HTML");
            }
            return resource.FileExtension is ".xml" or ".txt" or ".htm" or ".html" or ".rc" && LooksLikeText(bytes)
                ? Text(resource, bytes, "Text")
                : null;
        }

        private static ushort U16(byte[] b, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(offset, 2));
        private static short I16(byte[] b, int offset) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(offset, 2));
        private static uint U32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset, 4));
        private static int Align4(int offset) => (offset + 3) & ~3;

        private static string ZString(byte[] b, ref int offset)
        {
            var start = offset;
            while (U16(b, offset) != 0)
                offset += 2;
            var text = Encoding.Unicode.GetString(b, start, offset - start);
            offset += 2;
            return text;
        }

        // A string or an ordinal: 0 is empty, 0xFFFF is followed by an ordinal.
        private static string SzOrOrd(byte[] b, ref int offset)
        {
            var first = U16(b, offset);
            if (first == 0) { offset += 2; return ""; }
            if (first == 0xFFFF) { var ordinal = U16(b, offset + 2); offset += 4; return "#" + ordinal; }
            return ZString(b, ref offset);
        }

        private static ResourcePreview? Icon(byte[] dib, string kind)
        {
            if (dib.Length >= 4 && dib[0] == 0x89 && dib[1] == (byte) 'P')
                return Image(dib, ".png", $"{kind} (PNG)");
            if (dib.Length < 40 || U32(dib, 0) != 40)
                return null;
            var width = (int) U32(dib, 4);
            var height = (int) U32(dib, 8) / 2;
            var planes = U16(dib, 12);
            var bitCount = U16(dib, 14);
            var ico = new byte[22 + dib.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), 1);
            ico[6] = (byte) (width >= 256 ? 0 : width);
            ico[7] = (byte) (height >= 256 ? 0 : height);
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10), planes);
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12), bitCount);
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(14), (uint) dib.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18), 22);
            dib.CopyTo(ico, 22);
            return Image(ico, ".ico", $"{kind} {width}x{height}, {bitCount} bpp");
        }

        // A string table block holds 16 strings; block n holds string IDs (n-1)*16 to n*16-1.
        private static ResourcePreview StringTable(ProgramResourceInstance resource, byte[] bytes)
        {
            var name = resource.Name ?? "";
            var dash = name.IndexOf('-');
            var block = int.TryParse(dash < 0 ? name : name[..dash], out var id) ? id : 0;
            var entries = new List<ResourcePreviewEntry>();
            var offset = 0;
            for (var i = 0; i < 16 && offset + 2 <= bytes.Length; ++i)
            {
                var length = U16(bytes, offset);
                offset += 2;
                if (length == 0) continue;
                var text = Encoding.Unicode.GetString(bytes, offset, length * 2);
                offset += length * 2;
                entries.Add(new(block > 0 ? ((block - 1) * 16 + i).ToString() : i.ToString(), text));
            }
            return new ResourcePreview(ResourcePreviewKind.Table, "String table", Entries: entries);
        }

        private sealed record VersionNode(string Key, int Type, byte[] Value, string? Text, List<VersionNode> Children);

        private static VersionNode VersionBlock(byte[] b, int start, out int length)
        {
            length = U16(b, start);
            var valueLength = U16(b, start + 2);
            var type = U16(b, start + 4);
            var offset = start + 6;
            var key = ZString(b, ref offset);
            offset = Align4(offset);
            var valueBytes = type == 1 ? valueLength * 2 : valueLength;
            valueBytes = Math.Min(valueBytes, Math.Max(0, Math.Min(b.Length, start + length) - offset));
            var value = b.AsSpan(offset, valueBytes).ToArray();
            var text = type == 1 ? Encoding.Unicode.GetString(value).TrimEnd('\0') : null;
            offset = Align4(offset + valueBytes);
            var children = new List<VersionNode>();
            var end = Math.Min(b.Length, start + length);
            while (offset + 6 <= end)
            {
                var child = VersionBlock(b, offset, out var childLength);
                if (childLength == 0) break;
                children.Add(child);
                offset = Align4(offset + childLength);
            }
            return new VersionNode(key, type, value, text, children);
        }

        private static ResourcePreview VersionInfo(byte[] bytes)
        {
            var root = VersionBlock(bytes, 0, out _);
            var entries = new List<ResourcePreviewEntry>();
            if (root.Value.Length >= 52 && U32(root.Value, 0) == 0xFEEF04BD)
            {
                static string Version(uint ms, uint ls) => $"{ms >> 16}.{ms & 0xFFFF}.{ls >> 16}.{ls & 0xFFFF}";
                entries.Add(new("FileVersion (fixed)", Version(U32(root.Value, 8), U32(root.Value, 12))));
                entries.Add(new("ProductVersion (fixed)", Version(U32(root.Value, 16), U32(root.Value, 20))));
            }
            foreach (var info in root.Children)
            {
                if (info.Key == "StringFileInfo")
                {
                    foreach (var table in info.Children)
                        foreach (var item in table.Children)
                            entries.Add(new(info.Children.Count > 1 ? $"{table.Key}/{item.Key}" : item.Key, item.Text ?? ""));
                }
                else if (info.Key == "VarFileInfo")
                {
                    foreach (var variable in info.Children)
                        entries.Add(new(variable.Key, string.Join(", ", Enumerable.Range(0, variable.Value.Length / 4)
                            .Select(i => $"{U16(variable.Value, i * 4):X4} {U16(variable.Value, i * 4 + 2):X4}"))));
                }
            }
            return new ResourcePreview(ResourcePreviewKind.Table, "Version information", Entries: entries);
        }

        private static ResourcePreview IconGroup(byte[] bytes, bool cursors)
        {
            var count = U16(bytes, 4);
            var entries = new List<ResourcePreviewEntry>();
            for (var i = 0; i < count && 6 + i * 14 + 14 <= bytes.Length; ++i)
            {
                var entry = 6 + i * 14;
                var width = cursors ? U16(bytes, entry) : bytes[entry] == 0 ? 256 : bytes[entry];
                var height = cursors ? U16(bytes, entry + 2) / 2 : bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
                var bitCount = U16(bytes, entry + 6);
                entries.Add(new($"{(cursors ? "Cursor" : "Icon")} {U16(bytes, entry + 12)}",
                    $"{width}x{height}, {bitCount} bpp, {U32(bytes, entry + 8)} bytes"));
            }
            return new ResourcePreview(ResourcePreviewKind.Table, cursors ? "Cursor group" : "Icon group", Entries: entries);
        }

        private static ResourcePreview MessageTable(byte[] bytes)
        {
            var blocks = U32(bytes, 0);
            var entries = new List<ResourcePreviewEntry>();
            for (var i = 0; i < blocks && entries.Count < 65536; ++i)
            {
                var low = U32(bytes, 4 + i * 12);
                var high = U32(bytes, 8 + i * 12);
                var offset = (int) U32(bytes, 12 + i * 12);
                for (var id = low; id <= high && offset + 4 <= bytes.Length; ++id)
                {
                    var length = U16(bytes, offset);
                    var unicode = (U16(bytes, offset + 2) & 1) != 0;
                    if (length < 4) break;
                    var text = (unicode ? Encoding.Unicode : Encoding.Latin1).GetString(bytes, offset + 4, length - 4);
                    entries.Add(new($"0x{id:X8}", text.TrimEnd('\0', '\r', '\n')));
                    offset += length;
                }
            }
            return new ResourcePreview(ResourcePreviewKind.Table, "Message table", Entries: entries);
        }

        private static ResourcePreview Accelerators(byte[] bytes)
        {
            var entries = new List<ResourcePreviewEntry>();
            for (var offset = 0; offset + 8 <= bytes.Length; offset += 8)
            {
                var flags = U16(bytes, offset);
                var key = U16(bytes, offset + 2);
                var modifiers = new List<string>();
                if ((flags & 0x08) != 0) modifiers.Add("Ctrl");
                if ((flags & 0x04) != 0) modifiers.Add("Shift");
                if ((flags & 0x10) != 0) modifiers.Add("Alt");
                var name = (flags & 0x01) != 0 ? $"VK 0x{key:X2}" : $"'{(char) key}'";
                entries.Add(new(string.Join("+", modifiers.Append(name)), $"command {U16(bytes, offset + 4)}"));
                if ((flags & 0x80) != 0) break;
            }
            return new ResourcePreview(ResourcePreviewKind.Table, "Accelerator table", Entries: entries);
        }

        private static ResourcePreview? Menu(byte[] bytes)
        {
            if (U16(bytes, 0) != 0)
                return null;
            var text = new StringBuilder("MENU\n");
            var offset = 4 + U16(bytes, 2);
            void Items(int depth)
            {
                while (offset + 2 <= bytes.Length)
                {
                    var flags = U16(bytes, offset);
                    offset += 2;
                    var popup = (flags & 0x10) != 0;
                    var id = popup ? 0 : U16(bytes, offset);
                    if (!popup) offset += 2;
                    var caption = ZString(bytes, ref offset);
                    var indent = new string(' ', depth * 2);
                    if (popup)
                    {
                        text.Append(indent).Append("POPUP \"").Append(caption).Append("\"\n");
                        Items(depth + 1);
                    }
                    else if (caption.Length == 0 && id == 0)
                        text.Append(indent).Append("MENUITEM SEPARATOR\n");
                    else
                        text.Append(indent).Append("MENUITEM \"").Append(caption).Append("\", ").Append(id).Append('\n');
                    if ((flags & 0x80) != 0) return;
                }
            }
            Items(1);
            return new ResourcePreview(ResourcePreviewKind.Text, "Menu", Text: text.ToString());
        }

        private static string ControlClass(string name) => name switch
        {
            "#128" => "BUTTON",
            "#129" => "EDIT",
            "#130" => "STATIC",
            "#131" => "LISTBOX",
            "#132" => "SCROLLBAR",
            "#133" => "COMBOBOX",
            _ => name,
        };

        private static ResourcePreview Dialog(byte[] bytes)
        {
            var extended = U16(bytes, 0) == 1 && U16(bytes, 2) == 0xFFFF;
            var offset = 0;
            uint style;
            int count;
            if (extended)
            {
                style = U32(bytes, 12);
                count = U16(bytes, 16);
                offset = 18;
            }
            else
            {
                style = U32(bytes, 0);
                count = U16(bytes, 8);
                offset = 10;
            }
            var (x, y, cx, cy) = (I16(bytes, offset), I16(bytes, offset + 2), I16(bytes, offset + 4), I16(bytes, offset + 6));
            offset += 8;
            var menu = SzOrOrd(bytes, ref offset);
            var windowClass = SzOrOrd(bytes, ref offset);
            var caption = ZString(bytes, ref offset);
            var text = new StringBuilder();
            text.Append(extended ? "DIALOGEX " : "DIALOG ").Append($"{x}, {y}, {cx}, {cy}\n");
            text.Append($"STYLE 0x{style:X8}\n");
            if (caption.Length > 0) text.Append($"CAPTION \"{caption}\"\n");
            if (menu.Length > 0) text.Append($"MENU {menu}\n");
            if (windowClass.Length > 0) text.Append($"CLASS {windowClass}\n");
            if ((style & 0x40) != 0)
            {
                var points = U16(bytes, offset);
                offset += extended ? 6 : 2;
                text.Append($"FONT {points}, \"{ZString(bytes, ref offset)}\"\n");
            }
            text.Append("BEGIN\n");
            for (var i = 0; i < count; ++i)
            {
                offset = Align4(offset);
                uint itemStyle;
                int id;
                if (extended)
                {
                    itemStyle = U32(bytes, offset + 8);
                    offset += 12;
                }
                else
                {
                    itemStyle = U32(bytes, offset);
                    offset += 8;
                }
                var (ix, iy, icx, icy) = (I16(bytes, offset), I16(bytes, offset + 2), I16(bytes, offset + 4), I16(bytes, offset + 6));
                offset += 8;
                if (extended) { id = (int) U32(bytes, offset); offset += 4; }
                else { id = U16(bytes, offset); offset += 2; }
                var control = ControlClass(SzOrOrd(bytes, ref offset));
                var title = SzOrOrd(bytes, ref offset);
                var extra = U16(bytes, offset);
                offset += 2 + extra;
                text.Append($"  CONTROL \"{title}\", {id}, \"{control}\", 0x{itemStyle:X8}, {ix}, {iy}, {icx}, {icy}\n");
            }
            text.Append("END\n");
            return new ResourcePreview(ResourcePreviewKind.Text, extended ? "Extended dialog template" : "Dialog template", Text: text.ToString());
        }

        private static bool LooksLikeText(byte[] bytes) =>
            bytes.Take(4096).All(b => b >= 0x20 || b is (byte) '\r' or (byte) '\n' or (byte) '\t' || b >= 0x80);

        private static ResourcePreview Text(ProgramResourceInstance resource, byte[] bytes, string description)
        {
            var length = Math.Min(bytes.Length, MaximumText);
            string text;
            if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                text = Encoding.Unicode.GetString(bytes, 2, length - 2);
            else if (length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                text = Encoding.BigEndianUnicode.GetString(bytes, 2, length - 2);
            else if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                text = Encoding.UTF8.GetString(bytes, 3, length - 3);
            else
            {
                Encoding encoding;
                try { encoding = resource.TextEncoding is { } name ? Encoding.GetEncoding(name) : Encoding.UTF8; }
                catch (ArgumentException) { encoding = Encoding.UTF8; }
                text = encoding.GetString(bytes, 0, length);
            }
            if (length < bytes.Length)
                text += $"\n... ({bytes.Length - length} more bytes)";
            return new ResourcePreview(ResourcePreviewKind.Text, description, Text: text.TrimEnd('\0'));
        }

        private static ResourcePreview Wave(byte[] bytes)
        {
            var entries = new List<ResourcePreviewEntry>();
            var offset = 12;
            uint byteRate = 0;
            while (offset + 8 <= bytes.Length)
            {
                var id = Encoding.ASCII.GetString(bytes, offset, 4);
                var size = (int) U32(bytes, offset + 4);
                if (id == "fmt " && size >= 16 && offset + 24 <= bytes.Length)
                {
                    entries.Add(new("Format", U16(bytes, offset + 8) == 1 ? "PCM" : $"0x{U16(bytes, offset + 8):X4}"));
                    entries.Add(new("Channels", U16(bytes, offset + 10).ToString()));
                    entries.Add(new("Sample rate", $"{U32(bytes, offset + 12)} Hz"));
                    byteRate = U32(bytes, offset + 16);
                    entries.Add(new("Bits per sample", U16(bytes, offset + 22).ToString()));
                }
                else if (id == "data" && byteRate > 0)
                    entries.Add(new("Duration", $"{(double) size / byteRate:0.###} s"));
                offset += 8 + size + (size & 1);
            }
            return new ResourcePreview(ResourcePreviewKind.Audio, "WAVE audio", Entries: entries);
        }
    }
}
