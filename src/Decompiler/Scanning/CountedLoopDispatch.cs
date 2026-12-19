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
using Reko.Core.Code;
using Reko.Core.Expressions;
using Reko.Core.Lib;
using Reko.Core.Operators;
using Reko.Core.Types;
using System.Collections.Generic;

namespace Reko.Scanning
{
    // A search loop can bound a dispatch even when the pointer itself is never
    // compared against a limit. On entry to iteration i, remaining = N - i
    // and cursor = start + i * stride. Only the match edge reaches the jump.
    internal static class CountedLoopDispatch
    {
        internal static TableExtent? TryRecover(Program program, IProcessorArchitecture arch,
            Block dispatch, Address site, Expression target)
        {
            if (dispatch.Statements.Count != 0 || dispatch.Pred.Count != 1 || dispatch.IsSynthesized ||
                arch.MemoryGranularity != 8 || arch.CodeMemoryGranularity != 8 ||
                target is not MemoryAccess { DataType: PrimitiveType entry } mem)
                return null;
            var offset = mem.EffectiveAddress;
            if (offset is SegmentedPointer seg)
            {
                if (arch.PointerType != PrimitiveType.SegPtr32 || site.Selector is not ushort cs ||
                    seg.BasePointer is not Constant { IsValid: true } selector ||
                    selector.ToUInt64() != cs || entry.Size != 2)
                    return null;
                offset = seg.Offset;
            }
            else if (site.Selector.HasValue || entry.Size != arch.PointerType.Size)
                return null;

            long displacement = 0;
            if (offset is BinaryExpression { Left: Identifier, Right: Constant { IsValid: true } delta } add &&
                add.Operator == Operator.IAdd)
            {
                offset = add.Left;
                displacement = delta.ToInt64();
            }
            if (offset is not Identifier cursor || cursor.Storage is not RegisterStorage ||
                cursor.DataType.BitSize != entry.BitSize || entry.BitSize is not (16 or 32 or 64) || entry.IsReal)
                return null;

            var header = dispatch.Pred[0];
            if (header.IsSynthesized || header.Pred.Count != 2 || header.Succ.Count != 2 || header.Statements.Count == 0 ||
                header.Statements[^1].Instruction is not Branch)
                return null;
            var latch = header.ElseBlock == dispatch ? header.ThenBlock : header.ElseBlock;
            if (latch == dispatch || latch.Pred.Count != 1 || latch.Pred[0] != header ||
                latch.Succ.Count != 2 || latch.ElseBlock == header || latch.Statements.Count == 0 ||
                latch.Statements[^1].Instruction is not Branch back || back.Target != header ||
                back.Condition is not BinaryExpression { Left: Identifier counter, Right: Constant zero } cond ||
                cond.Operator != Operator.Ne || !zero.IsZero || counter.Storage is not RegisterStorage ||
                counter.Storage.OverlapsWith(cursor.Storage))
                return null;
            var init = header.Pred[0] == latch ? header.Pred[1] : header.Pred[0];
            if (init == latch || init.Succ.Count != 1 ||
                !CheckUpdates(header, cursor, counter, advance: false) ||
                !CheckUpdates(latch, cursor, counter, advance: true))
                return null;
            var start = InitialValue(init, cursor);
            var count = InitialValue(init, counter);
            if (start is null || count is null || count.ToUInt64() is < 2 or > ValueSetEvaluator.MaxTransferTableEntries)
                return null;

            var n = (int) count.ToUInt64();
            var size = (ulong) (n * entry.Size);
            var max = Bits.Mask(0, (int) cursor.DataType.BitSize);
            var first = start.ToUInt64();
            // Reject wraparound of either the cursor or the last byte read.
            if (displacement < 0 || first > max - size || (ulong) displacement > max - first - (size - 1))
                return null;
            var table = site.NewOffset(first + (ulong) displacement);
            var result = ReadTable(program, arch, site, table, entry, n, size);
            if (result is null)
                return null;
            // A dispatch alone proves nothing about the search keys. Require a
            // real load through this cursor, in the same address space, before
            // using the jump vector as evidence for the end of the key range.
            if ((ulong) displacement >= size && ReadsKeys(header, cursor, entry, site))
                program.RecordArrayAccess(site.NewOffset(first), (int) entry.Size, 0, n - 1, table);
            result.Index = new ExpressionEmitter().ISub(count, counter);
            result.GuardInstrAddress = header.Statements[^1].Address;
            return result;
        }

        private static bool ReadsKeys(Block header, Identifier cursor, PrimitiveType entry, Address site)
        {
            foreach (var statement in header.Statements)
            {
                if (statement.Instruction is not Assignment { Src: MemoryAccess load } ||
                    load.DataType.Size != entry.Size)
                    continue;
                if (site.Selector is ushort cs)
                {
                    if (load.EffectiveAddress is SegmentedPointer
                        { BasePointer: Constant { IsValid: true } selector, Offset: var offset } &&
                        selector.ToUInt64() == cs && offset == cursor)
                        return true;
                }
                else if (load.EffectiveAddress == cursor)
                    return true;
            }
            return false;
        }

        // Validate the entire vector before publishing any accesses or CFG edges.
        private static TableExtent? ReadTable(Program program, IProcessorArchitecture arch,
            Address site, Address table, PrimitiveType entry, int n, ulong size)
        {
            var accesses = new Dictionary<Address, DataType>();
            var targets = new List<Address>();
            for (int i = 0; i < n; ++i)
            {
                var slot = table + i * entry.Size;
                if (!program.TryCreateImageReader(arch, slot, out var reader) ||
                    !reader.TryRead(entry, out var word))
                    return null;
                var address = site.Selector.HasValue
                    ? site.NewOffset(word.ToUInt64())
                    : arch.MakeAddressFromConstant(word, true);
                if (!program.Memory.IsExecutableAddress(address) ||
                    (address.Offset >= table.Offset && address.Offset - table.Offset < size))
                    return null;
                accesses.Add(slot, entry);
                targets.Add(address);
            }
            return new TableExtent
            {
                Accesses = accesses,
                Targets = targets
            };
        }

        private static Constant? InitialValue(Block block, Identifier id)
        {
            for (int i = block.Statements.Count - 1; i >= 0; --i)
            {
                if (block.Statements[i].Instruction is not Assignment ass)
                    return null;
                if (ass.Dst == id)
                    return ass.Src is Constant { IsValid: true } c && c.DataType.BitSize == id.DataType.BitSize ? c : null;
                if (ass.Dst.Storage.OverlapsWith(id.Storage))
                    return null;
            }
            return null;
        }

        private static bool CheckUpdates(Block block, Identifier cursor, Identifier counter, bool advance)
        {
            bool incremented = false;
            bool decremented = false;
            for (int i = 0; i < block.Statements.Count - 1; ++i)
            {
                if (block.Statements[i].Instruction is not Assignment ass)
                    return false;
                if (ass.Dst == cursor)
                {
                    if (!advance || incremented || ass.Src is not BinaryExpression { Right: Constant stride } add ||
                        add.Operator != Operator.IAdd || add.Left != cursor || stride.ToUInt64() != (ulong) cursor.DataType.Size)
                        return false;
                    incremented = true;
                }
                else if (ass.Dst == counter)
                {
                    if (!advance || decremented || ass.Src is not BinaryExpression { Right: Constant one } sub ||
                        sub.Operator != Operator.ISub || sub.Left != counter || one.ToUInt64() != 1)
                        return false;
                    decremented = true;
                }
                else if (ass.Dst.Storage.OverlapsWith(cursor.Storage) || ass.Dst.Storage.OverlapsWith(counter.Storage))
                    return false;
            }
            return !advance || (incremented && decremented);
        }
    }
}
