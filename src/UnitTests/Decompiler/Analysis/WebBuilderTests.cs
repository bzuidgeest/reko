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

using Moq;
using NUnit.Framework;
using Reko.Analysis;
using Reko.Core;
using Reko.Core.Analysis;
using Reko.Core.Code;
using Reko.Core.Types;
using Reko.Core.Expressions;
using Reko.Core.Rtl;
using Reko.Core.Serialization;
using Reko.Core.Services;
using Reko.Services;
using Reko.Typing;
using Reko.UnitTests.Mocks;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;

namespace Reko.UnitTests.Decompiler.Analysis
{
    [TestFixture]
	public class WebBuilderTests : AnalysisTestBase
	{
        private static void DestroySsa(SsaProcedureBuilder m)
        {
            var listener = new FakeDecompilerEventListener();
            var context = new AnalysisContext(new Program(), m.Procedure, null, null, listener);
            new WebBuilder(context, new Dictionary<Identifier, LinearInductionVariable>()).Transform(m.Ssa);
            Assert.That(listener.LastDiagnostic, Is.Null);
            new UnSsaTransform(false).Transform(m.Ssa);
        }

        [Test]
        public void Web_PreserveUnscaledSwitchIndexAndBothPathsToJoin()
        {
            var m = new SsaProcedureBuilder();
            var reg = m.RegisterStorage("r", PrimitiveType.Word16);
            var index = m.Reg("index", reg);
            var offset = m.Reg("offset", reg);
            var result = m.Reg("result", reg);
            m.AddDefToEntryBlock(index);
            var guard = m.Label("guard");
            m.BranchIf(m.Lt(index, 3), "dispatch");
            var miss = m.Label("miss");
            m.Goto("join");
            var dispatch = m.Label("dispatch");
            m.Assign(offset, m.Shl(index, 1));
            m.Switch(index, "other", "join", "join");
            m.Label("other");
            m.Return(m.Word16(42));
            var join = m.Label("join");
            m.Phi(result, (index, "miss"), (offset, "dispatch"), (offset, "dispatch"));
            m.Return(result);

            DestroySsa(m);

            var branch = (Branch) guard.Statements.Last().Instruction;
            var selector = ((BinaryExpression) branch.Condition).Left;
            var shift = (Assignment) dispatch.Statements.First().Instruction;
            var sw = (SwitchInstruction) dispatch.Statements.Last().Instruction;
            Assert.That(sw.Expression, Is.SameAs(selector));
            Assert.That(((BinaryExpression) shift.Src).Left, Is.SameAs(selector));
            Assert.That(shift.Dst, Is.Not.SameAs(selector));
            Assert.That(sw.Targets[1], Is.SameAs(join));
            Assert.That(sw.Targets[2], Is.SameAs(join));

            var fromMiss = (Assignment) miss.Statements.Single().Instruction;
            var fromDispatch = (Assignment) dispatch.Statements[1].Instruction;
            Assert.That(dispatch.Statements.Count, Is.EqualTo(3));
            Assert.That(fromMiss.Src, Is.SameAs(selector));
            Assert.That(fromDispatch.Src, Is.SameAs(shift.Dst));
            Assert.That(fromDispatch.Dst, Is.SameAs(fromMiss.Dst));
            var copy = (Assignment) join.Statements.First().Instruction;
            Assert.That(copy.Src, Is.SameAs(fromMiss.Dst));
            Assert.That(((ReturnInstruction) join.Statements.Last().Instruction).Expression, Is.SameAs(copy.Dst));

            // Type analysis must not spread a join's union alternatives back
            // into either the unscaled selector or the scaled offset.
            var store = new TypeStore();
            var eqb = new EquivalenceClassBuilder(new TypeFactory(), store, new FakeDecompilerEventListener());
            fromMiss.Accept(eqb);
            fromDispatch.Accept(eqb);
            copy.Accept(eqb);
            Assert.That(store.GetTypeVariable(selector).Class, Is.Not.SameAs(store.GetTypeVariable(copy.Dst).Class));
            Assert.That(store.GetTypeVariable(selector).Class, Is.Not.SameAs(store.GetTypeVariable(shift.Dst).Class));
        }

        [Test]
        public void Web_PreserveParallelCopiesOnBackEdge()
        {
            var m = new SsaProcedureBuilder();
            var a = m.Reg32("a");
            var b = m.Reg32("b");
            var x = m.Reg32("x");
            var y = m.Reg32("y");
            m.AddDefToEntryBlock(a);
            m.AddDefToEntryBlock(b);
            m.Label("start");
            var loop = m.Label("loop");
            m.Phi(x, (a, "start"), (y, "loop"));
            m.Phi(y, (b, "start"), (x, "loop"));
            m.BranchIf(m.Ne(x, 0), "loop");
            m.Return(y);

            DestroySsa(m);

            var assignments = loop.Statements.Select(s => s.Instruction).OfType<Assignment>().ToArray();
            Assert.That(assignments.Length, Is.EqualTo(4));
            var xTemp = assignments.Single(s => s.Dst == x).Src;
            var yTemp = assignments.Single(s => s.Dst == y).Src;
            Assert.That(xTemp, Is.Not.SameAs(yTemp));
            Assert.That(assignments.Single(s => s.Dst == xTemp).Src, Is.SameAs(y));
            Assert.That(assignments.Single(s => s.Dst == yTemp).Src, Is.SameAs(x));
            Assert.That(loop.Statements.Last().Instruction, Is.TypeOf<Branch>());
        }

        [Test]
        public void Web_CoalesceDisjointAlternativesWithoutCopies()
        {
            var m = new SsaProcedureBuilder();
            var flag = m.Reg32("flag");
            var x = m.Reg32("x");
            var y = m.Reg32("y");
            var result = m.Reg32("result");
            m.AddDefToEntryBlock(flag);
            m.BranchIf(m.Ne(flag, 0), "right");
            var left = m.Label("left");
            m.Assign(x, 1);
            m.Goto("join");
            var right = m.Label("right");
            m.Assign(y, 2);
            var join = m.Label("join");
            m.Phi(result, (x, "left"), (y, "right"));
            m.Return(result);

            DestroySsa(m);

            var returned = ((ReturnInstruction) join.Statements.Single().Instruction).Expression;
            Assert.That(((Assignment) left.Statements.Single().Instruction).Dst, Is.SameAs(returned));
            Assert.That(((Assignment) right.Statements.Single().Instruction).Dst, Is.SameAs(returned));
        }

		[Test]
		public void WebNestedRepeats()
		{
			RunFileTest_x86_real("Fragments/nested_repeats.asm", "Analysis/WebNestedRepeats.txt");
		}

		[Test]
		public void WebWhileLoop()
		{
			RunFileTest_x86_real("Fragments/while_loop.asm", "Analysis/WebWhileLoop.txt");
		}

		[Test]
        [Category(Categories.IntegrationTests)]
        public void WebGlobalHandle()
        {
            Given_FakeWin32Platform();
            this.platformMock.Setup(p => p.ResolveImportByName(It.IsAny<string>(), It.IsAny<string>())).Returns((Expression) null);
            this.platformMock.Setup(p => p.DataTypeFromImportName(It.IsAny<string>()))
                .Returns((ValueTuple<string, SerializedType, SerializedType>?) null);
            this.platformMock.Setup(p => p.ResolveIndirectCall(It.IsAny<RtlCall>())).Returns((Address?)null);

			RunFileTest_x86_32("Fragments/import32/GlobalHandle.asm", "Analysis/WebGlobalHandle.txt");
		}

		[Test]
        public void WebSuccessiveDecs()
		{
			RunFileTest_x86_real("Fragments/multiple/successivedecs.asm", "Analysis/WebSuccessiveDecs.txt");
		}

		private void Build(Program program)
		{
            var eventListener = new FakeDecompilerEventListener();
            var sc = new ServiceContainer();
            sc.AddService<IEventListener>(eventListener);
            sc.AddService<IDecompilerEventListener>(eventListener);
            var dfa = new DataFlowAnalysis(program, null, sc);
			var ssts = dfa.UntangleProcedures();
			foreach (Procedure proc in program.Procedures.Values)
			{
                var context = new AnalysisContext(program, proc, null, sc, eventListener);
                var sst = ssts.Single(s => s.SsaState.Procedure == proc);
				var ssa = sst.SsaState;

				Coalescer coa = new Coalescer(context);
				coa.Transform(ssa);

				DeadCode.Eliminate(ssa);

                WebBuilder web = new WebBuilder(context, new Dictionary<Identifier, LinearInductionVariable>());
				web.Transform(ssa);

                var unssa = new UnSsaTransform(false);
                unssa.Transform(ssa);
            }
        }

		protected override void RunTest(Program program, TextWriter writer)
		{
			Build(program);
			foreach (Procedure proc in program.Procedures.Values)
			{
				proc.Write(false, writer);
				writer.WriteLine();
			}
		}	
	}
}
