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
using System.Collections.Generic;

namespace Reko.Core.Loading
{
    /// <summary>
    /// The columns import lists can be sorted by.
    /// </summary>
    public enum ImportSortColumn
    {
        /// <summary>The address of the import reference.</summary>
        Address,
        /// <summary>The imported module.</summary>
        Module,
        /// <summary>The imported name or ordinal.</summary>
        Name,
    }

    /// <summary>
    /// Orders import references by a column, as the import list of the user
    /// interface sorts them when a column header is clicked.
    /// </summary>
    public sealed class ImportReferenceComparer : IComparer<ImportReference>
    {
        /// <summary>
        /// Constructs a comparer sorting by <paramref name="column"/>.
        /// </summary>
        public ImportReferenceComparer(ImportSortColumn column, bool descending)
        {
            this.Column = column;
            this.Descending = descending;
        }

        /// <summary>The column sorted by.</summary>
        public ImportSortColumn Column { get; }

        /// <summary>True to sort in descending order.</summary>
        public bool Descending { get; }

        /// <inheritdoc/>
        public int Compare(ImportReference? x, ImportReference? y)
        {
            if (x is null || y is null)
                return x is null ? (y is null ? 0 : -1) : 1;
            var cmp = Column switch
            {
                ImportSortColumn.Address => x.ReferenceAddress.CompareTo(y.ReferenceAddress),
                ImportSortColumn.Module => CompareModuleNames(x, y),
                ImportSortColumn.Name => x.CompareTo(y),
                _ => 0,
            };
            return Descending ? -cmp : cmp;
        }

        private static int CompareModuleNames(ImportReference x, ImportReference y)
        {
            if (x.ModuleName is null)
                return y.ModuleName is null ? 0 : -1;
            if (y.ModuleName is null)
                return 1;
            return string.Compare(x.ModuleName, y.ModuleName, StringComparison.CurrentCulture);
        }
    }
}
