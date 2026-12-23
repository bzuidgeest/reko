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
using Reko.Core.Operators;
using Reko.Core.Types;
using System.Collections.Generic;
using System.Linq;

namespace Reko.Analysis
{
    // Match before strength reduction and web building erase the link between
    // the initial value, loop-header PHI and the value on the back edge.
    internal sealed class CountedPointerAccess : InstructionVisitorBase
    {
        private readonly Program program;
        private readonly int count;
        private readonly Dictionary<Identifier, (Constant Start, int Step)> cursors;

        private CountedPointerAccess(Program program, int count, Dictionary<Identifier, (Constant Start, int Step)> cursors)
        {
            this.program = program;
            this.count = count;
            this.cursors = cursors;
        }

        public static void Record(Program program, IEnumerable<LinearInductionVariableContext> variables)
        {
            if (program.Memory is null || program.Architecture.MemoryGranularity != 8)
                return;
            foreach (var group in variables.GroupBy(v => v.PhiStatement!.Block))
            {
                var loop = group.Key;
                if (loop.Succ.Count != 2 || loop.ThenBlock != loop || loop.Succ[0] == loop ||
                    loop.Statements.Last().Instruction is not Branch
                    {
                        Condition: BinaryExpression { Left: Identifier counter, Right: Constant { IsValid: true, IsZero: true } } test
                    } || test.Operator != Operator.Ne)
                    continue;

                var count = 0;
                var cursors = new Dictionary<Identifier, (Constant Start, int Step)>();
                foreach (var v in group)
                {
                    // Use the actual initializer. The IV finder may have adjusted
                    // the first observed value to include the first decrement.
                    if (v.InitialStatement?.Instruction is not Assignment { Src: Constant { IsValid: true } start } init ||
                        v.PhiStatement?.Instruction is not PhiAssignment phi ||
                        v.DeltaStatement?.Instruction is not Assignment { Src: BinaryExpression update } delta ||
                        v.DeltaStatement.Block != loop || update.Left != phi.Dst ||
                        v.DeltaValue is not { IsValid: true } step ||
                        !phi.Src.Arguments.Any(a => a.Block == loop && a.Value == delta.Dst) ||
                        !phi.Src.Arguments.Any(a => a.Block != loop && a.Value == init.Dst))
                        continue;

                    if (delta.Dst == counter && step.ToInt64() == -1 && start.ToUInt64() is > 0 and < int.MaxValue)
                        count = start.ToInt32();
                    else if (step.ToInt64() is >= 1 and <= 8)
                        cursors[phi.Dst] = (start, step.ToInt32());
                }
                if (count == 0 || cursors.Count == 0)
                    continue;
                var visitor = new CountedPointerAccess(program, count, cursors);
                foreach (var stm in loop.Statements)
                {
                    if (stm.Instruction is Assignment or Store)
                        stm.Instruction.Accept(visitor);
                }
            }
        }

        // A conditional arm need not run on every iteration.
        public override void VisitConditionalExpression(ConditionalExpression cond) { }

        public override void VisitMemoryAccess(MemoryAccess access)
        {
            if (access.DataType.Size is < 1 or > 8)
                return;
            var width = (int) access.DataType.Size;
            Address address;
            if (access.EffectiveAddress is SegmentedPointer
                { BasePointer: Constant { IsValid: true } seg, Offset: Identifier offset } &&
                program.Architecture.PointerType == PrimitiveType.SegPtr32 &&
                cursors.TryGetValue(offset, out var cursor) && cursor.Step == width &&
                offset.DataType.BitSize == 16 && seg.ToUInt64() <= ushort.MaxValue && cursor.Start.ToUInt64() <= ushort.MaxValue)
                address = Address.SegPtr(seg.ToUInt16(), cursor.Start.ToUInt16());
            else if (access.EffectiveAddress is Identifier ptr &&
                program.Architecture.PointerType != PrimitiveType.SegPtr32 &&
                ptr.DataType.BitSize == program.Architecture.PointerType.BitSize &&
                cursors.TryGetValue(ptr, out cursor) && cursor.Step == width &&
                program.TryInterpretAsAddress(cursor.Start, false, out var flat))
                address = flat;
            else
                return;

            var size = (long) count * width;
            if (address + size - address != size ||
                !program.SegmentMap.TryFindSegment(address, out var segment) ||
                size > (long) segment.ContentSize - (address - segment.Address))
                return;
            program.RecordCountedArrayAccess(address, width, count);
        }
    }
}
