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

using System.Collections.Generic;

namespace Reko.Core.Graphs
{
    /// <summary>
    /// The displayable control flow graph of a procedure: the blocks reachable
    /// from its first block, in breadth-first order, and the edges between them.
    /// The synthetic entry block is omitted, as user interfaces don't show it.
    /// </summary>
    public sealed class ProcedureFlowGraph
    {
        private ProcedureFlowGraph(IReadOnlyList<Block> blocks, IReadOnlyList<(Block From, Block To)> edges)
        {
            Blocks = blocks;
            Edges = edges;
        }

        /// <summary>
        /// The blocks of the graph in breadth-first order.
        /// </summary>
        public IReadOnlyList<Block> Blocks { get; }

        /// <summary>
        /// The control flow edges between the blocks.
        /// </summary>
        public IReadOnlyList<(Block From, Block To)> Edges { get; }

        /// <summary>
        /// Builds the graph of <paramref name="procedure"/>.
        /// </summary>
        public static ProcedureFlowGraph Create(Procedure procedure)
        {
            var blocks = new List<Block>();
            var edges = new List<(Block, Block)>();
            var entry = procedure.EntryBlock;
            if (entry.Succ.Count == 0)
                return new ProcedureFlowGraph(blocks, edges);
            var visited = new HashSet<Block>();
            var queue = new Queue<Block>();
            queue.Enqueue(entry.Succ[0]);
            while (queue.TryDequeue(out var block))
            {
                if (!visited.Add(block))
                    continue;
                blocks.Add(block);
                foreach (var succ in block.Succ)
                {
                    if (succ is null || succ == entry)
                        continue;
                    edges.Add((block, succ));
                    queue.Enqueue(succ);
                }
            }
            return new ProcedureFlowGraph(blocks, edges);
        }
    }
}
