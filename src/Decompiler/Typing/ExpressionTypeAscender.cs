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
using Reko.Core.Expressions;
using Reko.Core.Types;
using Reko.Core.Lib;
using Reko.Core.Operators;

namespace Reko.Typing
{
    /// <summary>
    /// Collect type information by pulling type information from
    /// the leaves of expression trees to their roots.
    /// </summary>
    /// <remarks>
    /// <code>
    ///    root
    ///  ↑ /  \ ↑
    /// leaf  leaf
    /// </code>
    /// </remarks>
    public class ExpressionTypeAscender : ExpressionTypeAscenderBase
    {
        private readonly Program program;
        private readonly ITypeStore store;
        private readonly Unifier unifier;

        /// <summary>
        /// Constructs an instance of the <see cref="ExpressionTypeAscender"/> class.
        /// </summary>
        /// <param name="program">Program being analyzed.</param>
        /// <param name="store">Type store containing all types.</param>
        /// <param name="factory">Type factory used to create data types.</param>
        public ExpressionTypeAscender(
            Program program,
            TypeStore store,
            TypeFactory factory) :
                base(program, factory)
        {
            this.program = program;
            this.store = store;
            this.unifier = new DataTypeBuilderUnifier(factory, store);
        }

        /// <inheritdoc/>
        protected override DataType RecordDataType(DataType dt, Expression exp)
        {
            var tv = store.GetTypeVariable(exp);
            if (exp is ArrayAccess access)
                RecordArrayWindow(access);
            tv.DataType = unifier.Unify(tv.DataType, dt)!;
            tv.OriginalDataType = unifier.Unify(tv.OriginalDataType, dt)!;
            return tv.DataType;
        }

        // ExpressionNormalizer represents a scaled load as array[index * width].
        // Preserve the base even when a loop starts partway through the array.
        // Unrelated absolute loads at nearby addresses are not evidence of aliasing.
        private void RecordArrayWindow(ArrayAccess access)
        {
            if (access.Index is not BinaryExpression { Operator: IMulOperator, Right: Constant { IsValid: true } scale } mul ||
                access.DataType.Size is < 1 or > 8 || scale.ToUInt64() != (ulong) access.DataType.Size ||
                program.Memory is null || program.Architecture.MemoryGranularity != 8)
                return;
            int width = (int) access.DataType.Size;
            int low, high;
            if (mul.Left is Constant { IsValid: true } index && index.ToUInt64() <= int.MaxValue)
            {
                low = high = index.ToInt32();
            }
            else if (mul.Left is Identifier id && program.InductionVariables.TryGetValue(id, out var iv) &&
                iv.Initial is { IsValid: true } start && iv.Final is { IsValid: true } end &&
                iv.Delta is { IsValid: true } delta && start.ToUInt64() <= int.MaxValue && end.ToUInt64() <= int.MaxValue)
            {
                // Final is exclusive. Reject wrapping and non-contiguous walks.
                if (delta.ToInt64() == 1 && start.ToUInt64() < end.ToUInt64())
                    (low, high) = (start.ToInt32(), end.ToInt32() - 1);
                else if (delta.ToInt64() == -1 && start.ToUInt64() > end.ToUInt64())
                    (low, high) = (end.ToInt32() + 1, start.ToInt32());
                else
                    return;
            }
            else
                return;

            Address address;
            if (access.Array is SegmentedPointer { BasePointer: Constant { IsValid: true } seg, Offset: Constant { IsValid: true } off } &&
                program.Architecture.PointerType == PrimitiveType.SegPtr32 && seg.ToUInt64() <= ushort.MaxValue && off.ToUInt64() <= ushort.MaxValue)
                address = Address.SegPtr(seg.ToUInt16(), off.ToUInt16());
            else if (access.Array is Address absolute)
                address = absolute;
            else if (access.Array is not Constant { IsValid: true } || program.Architecture.PointerType == PrimitiveType.SegPtr32 ||
                !program.TryInterpretAsAddress(access.Array, false, out address))
                return;

            ulong last = ((ulong) high + 1) * (ulong) width - 1;
            ulong max = Bits.Mask(0, address.Selector.HasValue ? 16 : (int) address.DataType.BitSize);
            if (last <= max && address.Offset <= max - last && last <= Bits.Mask(0, (int) mul.DataType.BitSize) &&
                program.Memory.IsValidAddress(address) && program.Memory.IsValidAddress(address + (long) last))
                program.RecordArrayAccess(address, width, low, high);
        }

        /// <inheritdoc/>
        protected override DataType EnsureDataType(DataType dt, Expression exp)
        {
            var tv = store.GetTypeVariable(exp);
            if (tv.DataType is null)
            {
                tv.DataType = dt;
                tv.OriginalDataType = dt;
            }
            return tv.DataType;
        }
    }
}
