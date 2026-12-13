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
using System.Linq;
using System.Text;

namespace Reko.Scanning
{
    /// <summary>
    /// Renders the details column of an address search hit. User interfaces
    /// switch between renderings with their View as code/strings/data commands.
    /// </summary>
    public abstract class AddressSearchDetails
    {
        /// <summary>
        /// Renders the details of <paramref name="hit"/>.
        /// </summary>
        public abstract string RenderHit(AddressSearchHit hit);
    }

    /// <summary>
    /// Renders a hit as its first four disassembled instructions.
    /// </summary>
    public class CodeSearchDetails : AddressSearchDetails
    {
        /// <inheritdoc/>
        public override string RenderHit(AddressSearchHit hit)
        {
            try
            {
                var dasm = hit.Program.CreateDisassembler(hit.Program.Architecture, hit.Address);
                return string.Join("; ", dasm.Take(4).Select(inst => inst.ToString().Replace('\t', ' ')));
            }
            catch
            {
                return "<invalid>";
            }
        }
    }

    /// <summary>
    /// Renders a hit as up to 16 bytes, stopping at the first zero byte.
    /// </summary>
    public class DataSearchDetails : AddressSearchDetails
    {
        /// <inheritdoc/>
        public override string RenderHit(AddressSearchHit hit)
        {
            var arch = hit.Program.Architecture;
            if (!hit.Program.TryCreateImageReader(arch, hit.Address, out var rdr))
                return "";
            var sb = new StringBuilder();
            int cb = 0;
            while (rdr.IsValid)
            {
                var ch = rdr.ReadByte();
                if (ch == 0 || cb >= 16)
                    break;
                sb.AppendFormat("{0:X2} ", (uint) ch);
                ++cb;
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Renders a hit as a string decoded with the encoding of the string search.
    /// </summary>
    public class StringSearchDetails : AddressSearchDetails
    {
        /// <summary>
        /// Constructs a string rendering for hits found with <paramref name="criteria"/>.
        /// </summary>
        public StringSearchDetails(StringFinderCriteria criteria)
        {
            this.Criteria = criteria;
        }

        /// <summary>
        /// The criteria of the string search.
        /// </summary>
        public StringFinderCriteria Criteria { get; }

        /// <inheritdoc/>
        public override string RenderHit(AddressSearchHit hit)
        {
            var arch = hit.Program.Architecture;
            if (!hit.Program.TryCreateImageReader(arch, hit.Address, out var rdr))
                return "";
            var bytes = rdr.ReadBytes(hit.Length);
            return Criteria.Encoding.GetString(bytes.ToArray());
        }
    }
}
