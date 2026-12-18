# Counted search loops leave indirect jump targets undecoded

## Summary

The recursive scanner can miss the destinations of an indirect jump when a
loop bounds a table cursor through a separate countdown register. The scanner
then models the jump as a call followed by a return. Reachable instructions
appear as data, and the C output omits the corresponding case bodies.

The attached engine patch recovers the slots that this dispatch can use.
The full lengths of the underlying arrays may still be unknown.

## Reproduction with the sample

Tested on Linux x86-64, .NET SDK 10.0.116, Release, starting from
`ec319509439cd3bb2698fb3b5fd9ba60ec732ed4`. The input is the DOS version
of *Fury of the Furries* `INTRO.EXE`, 51,819 bytes, SHA-256
`74da0b2c2f0550c86416db75b1a7b570470d60d85fa8814685b6e7458450cb6d`.
The sample is omitted. Synthetic tests below exercise the same control flow.

From the repository root, build the runtime and plugins with `./build.sh`
if necessary. Set `INTRO_EXE` to the input's absolute path. Run these commands
before and after applying the patch, using a fresh output directory each time.

```sh
dotnet build src/Drivers/CmdLine/CmdLine.csproj -c Release -p:Platform=x64 -p:SolutionDir="$PWD/src/"
runner="$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0/reko.dll"
work=$(mktemp -d)
cp "$INTRO_EXE" "$work/INTRO.EXE"
(
    cd "$work" || exit 1
    dotnet "$runner" decompile INTRO.EXE > run.log 2>&1
    grep -c 'Expected sizes of arrays' run.log
    grep -c 'switch (' INTRO.reko/INTRO_0F2C.c
    sed -n '/^word16 fn0F2C_11EB(/,/^}/p' INTRO.reko/INTRO_0F2C.c
    grep -E '^l0F2C_(1216|1360|13D8):|^0F2C:1216 ' INTRO.reko/INTRO_0F2C.asm
)
```

## Actual and expected results

In `fn0F2C_11EB`, the generated code calls `bx_17[7]()` and returns.
The listing prints bytes at `0F2C:1216` as data. The log includes the warning
`Expected sizes of arrays to have been determined by now` at `0F2C:140F`.

The instruction at `0F2C:1212` is a near jump. The expected control flow
branches to one of three distinct blocks in the same procedure, preserving
the order and repeated destinations of seven possible slots.

```asm
    mov  cx,7
    mov  bx,1401h
search:
    mov  ax,cs:[bx]
    cmp  ax,[bp-6]
    jz   match
    add  bx,2
    loop search
    jmp  13FFh
match:
    jmp  word ptr cs:[bx+0Eh]
```

| Iteration index | Key at 1401h + 2i | Jump offset at 140Fh + 2i |
| --- | --- | --- |
| 0 | 0 | 1216h |
| 1 | 4 | 1360h |
| 2–6 | 8, 16, 32, 64, 128 | 13D8h for each slot |

## Cause and fix

The usual backward slice cannot establish a range for BX here. The comparison
selects a matching key, while CX limits the retries. At the jump, the scanner
already has both predecessors of the loop header, the initial assignments,
and the back edge.

On iteration `i`, the remaining count is `N - i` and the cursor is
`start + i * stride`. The retry edge decrements the count once, advances
the cursor once, and branches back only while the count is nonzero.
A match can therefore dispatch with `0 <= i < N`. The selector is
`N - remaining`, computed at the header before the match branch. An early
match may skip later iterations. The program may also use a prefix of a
larger table. Neither observation establishes the declared array length.

The fallback runs only for an unresolved indirect goto after the existing
slicer declines. User-supplied tables keep priority. It checks the block
graph and register assignments, including overlapping register writes.
It requires constant initial values, a matching entry stride, and either
a flat pointer or a near offset using a known matching code selector.
It rejects wraparound and counts outside the scanner's limits. All slots
must be readable and all destinations executable and outside the table
span. A bad last entry invalidates the whole candidate before the scanner
publishes any table accesses or edges. The existing switch and target
scanning code consumes the result.

The rule deliberately excludes other loop shapes, runtime counts, relative
target encodings and indirect calls. As with other static jump-table recovery,
it assumes the image represents the target entries at execution time.
Executable memory alone cannot guarantee valid code. No general array
sizing rule or diagnostic suppression is introduced.

## Regression tests without the executable

Save the diff below as `counted-search.patch` in the repository root. Start
with the tests alone to see the failure, then apply the engine changes.

```sh
git apply --check counted-search.patch
git apply --include='src/UnitTests/*' counted-search.patch
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 --filter 'Name~CountedSearch'
git apply --include='src/Decompiler/*' counted-search.patch
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 --filter 'Name~CountedSearch'
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 \
  --filter 'FullyQualifiedName~Reko.UnitTests.Decompiler|FullyQualifiedName~Reko.UnitTests.Arch.X86'
```

The 16-bit test searches three of four entries. It expects destinations
`17h, 18h, 17h` and checks that the valid fourth destination stays unscanned.
A flat 32-bit test changes the register, count, displacement, and stride.
Negative cases cover zero, single and unknown counts, a wrong stride,
full and partial register writes, wraparound, truncation, a target inside
the table, and an invalid final target.

## Validation

| Check | Before | After |
| --- | --- | --- |
| Synthetic scanner tests | 2 failed, 11 passed | 13 passed |
| Switches in `INTRO_0F2C.c` | 1 | 15 |
| Procedure labels in `INTRO_0F2C.asm` | 22 | 26 |
| Array-size warning lines | 56 at 28 addresses | 28 at 14 addresses |
| Targets 1216h, 1360h, 13D8h | Undecoded | All three labeled and scanned |

The warning at `0F2C:140F` disappears. The independent key array at
`0F2C:1401` still has unknown length. The other log lines were identical.

The decompiler and x86 suite passed 2,968 tests with 37 skipped and zero
failures. Separately, before/after command-line runs produced byte-identical
generated files for `subjects/regressions/snowman-51/switch.dll` (7 files),
`subjects/Elf/ARM/switch/switch` (39 files) and
`subjects/PE/x86/import-ordinals/main.exe` (13 files). These checks cover
selected inputs and do not establish equivalence for all binaries.

## Patch

```diff
diff --git a/src/Decompiler/Scanning/BlockWorkitem.cs b/src/Decompiler/Scanning/BlockWorkitem.cs
index 4252eb1867..f22a9912c2 100644
--- a/src/Decompiler/Scanning/BlockWorkitem.cs
+++ b/src/Decompiler/Scanning/BlockWorkitem.cs
@@ -1153,7 +1153,8 @@ public void InsertSwitchIndexPreservingStatement(TableExtent te, Identifier idIn
             var bwsHost = new BackwardSlicerHost(program, this.arch);
             var rtlBlock = bwsHost.GetRtlBlock(blockCur!);
             var bws = new BackwardSlicer(bwsHost, rtlBlock, state);
-            return bws.DiscoverTableExtent(addrSwitch, xfer, listener);
+            return bws.DiscoverTableExtent(addrSwitch, xfer, listener)
+                ?? (xfer is RtlGoto ? CountedLoopDispatch.TryRecover(program, arch, blockCur!, addrSwitch, xfer.Target) : null);
         }
 
 
diff --git a/src/Decompiler/Scanning/ValueSetEvaluator.cs b/src/Decompiler/Scanning/ValueSetEvaluator.cs
index a13faafbad..ee35dcde42 100644
--- a/src/Decompiler/Scanning/ValueSetEvaluator.cs
+++ b/src/Decompiler/Scanning/ValueSetEvaluator.cs
@@ -41,7 +41,7 @@ namespace Reko.Scanning
     /// </remarks>
     public class ValueSetEvaluator : ExpressionVisitor<ValueSet, BitRange>
     {
-        private const int MaxTransferTableEntries = 2000;
+        internal const int MaxTransferTableEntries = 2000;
 
         private readonly IProcessorArchitecture arch;
         private readonly IMemory memory;
diff --git a/src/UnitTests/Decompiler/Scanning/Scanner.X86Tests.cs b/src/UnitTests/Decompiler/Scanning/Scanner.X86Tests.cs
index 193a448894..0bdec57197 100644
--- a/src/UnitTests/Decompiler/Scanning/Scanner.X86Tests.cs
+++ b/src/UnitTests/Decompiler/Scanning/Scanner.X86Tests.cs
@@ -22,6 +22,7 @@
 using Reko.Arch.X86;
 using Reko.Arch.X86.Assembler;
 using Reko.Core;
+using Reko.Core.Code;
 using Reko.Core.Loading;
 using Reko.Core.Services;
 using Reko.Environments.Msdos;
@@ -56,7 +57,7 @@ private void BuildTest32(Action<X86Assembler> asmProg)
         {
             sc = new ServiceContainer();
             arch = new X86ArchitectureFlat32(sc, "x86-protected-32", new Dictionary<string, object>());
-            BuildTest(Address.Ptr32(0x00100000), new FakePlatform(sc, null), asmProg);
+            BuildTest(Address.Ptr32(0x00100000), new FakePlatform(sc, arch), asmProg);
         }
 
         private void BuildTest(Address addrBase, IPlatform platform, Action<X86Assembler> asmProg)
@@ -100,6 +101,101 @@ private void DumpProgram(Scanner scanner)
             }
         }
 
+        // Search the first three of four keys. The target table has a fourth
+        // valid entry too, but this dispatch cannot reach it.
+        private static byte[] CountedSearch16() =>
+        [
+            0xB9, 3, 0,                 // mov cx,3
+            0xBB, 0x20, 0,              // mov bx,20h
+            0x2E, 0x8B, 0x07,           // mov ax,cs:[bx]
+            0x3B, 0xC2,                 // cmp ax,dx
+            0x74, 6,                    // je match
+            0x83, 0xC3, 2,              // add bx,2
+            0xE2, 0xF4,                 // loop search
+            0xC3,                       // ret
+            0x2E, 0xFF, 0x67, 8,        // match: jmp word ptr cs:[bx+8]
+            0xC3, 0xC3, 0xC3, 0, 0, 0, 0, 0, 0,
+            1, 0, 3, 0, 5, 0, 7, 0,
+            0x17, 0, 0x18, 0, 0x17, 0, 0x19, 0
+        ];
+
+        [Test]
+        public void CountedSearch_RecoversOnlyReachableSlotsInOrder()
+        {
+            BuildTest16(m => m.Db(CountedSearch16()));
+            var proc = program.Procedures.Values[0];
+            var sw = proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>().Single();
+            Assert.That(sw.Targets.Select(b => b.Address.Offset), Is.EqualTo(new[] { 0x17, 0x18, 0x17 }));
+            Assert.That(proc.Statements.Any(s => s.Address.Offset == 0x19), Is.False);
+        }
+
+        [Test]
+        public void CountedSearch_FlatPointerWithDifferentRegisterAndStride()
+        {
+            BuildTest32(m =>
+            {
+                m.Db(
+                    0xB9, 2, 0, 0, 0,           // mov ecx,2
+                    0xBE, 0x30, 0, 0x10, 0,    // mov esi,00100030h
+                    0x8B, 0x06,                 // mov eax,[esi]
+                    0x3B, 0xC2,                 // cmp eax,edx
+                    0x74, 6,                    // je match
+                    0x83, 0xC6, 4,              // add esi,4
+                    0xE2, 0xF5,                 // loop search
+                    0xC3,                       // ret
+                    0xFF, 0x66, 0x0C,           // match: jmp [esi+0Ch]
+                    0xC3, 0xC3);
+                m.Db(new byte[0x30 - 0x1B]);
+                m.Db(1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0);
+                m.Db(0x1A, 0, 0x10, 0, 0x19, 0, 0x10, 0);
+            });
+            var proc = program.Procedures.Values[0];
+            var sw = proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>().Single();
+            Assert.That(sw.Targets.Select(b => b.Address.Offset), Is.EqualTo(new[] { 0x0010001A, 0x00100019 }));
+        }
+
+        [Test]
+        public void CountedSearch_RejectsPartialRegisterWrite()
+        {
+            var bytes = CountedSearch16();
+            bytes[7] = 0x8A;
+            bytes[8] = 0x1F; // mov bl,cs:[bx] changes part of the cursor.
+            AssertNoDispatch(bytes);
+        }
+
+        [Test]
+        public void CountedSearch_RejectsWrappedTableBase()
+        {
+            var bytes = CountedSearch16();
+            bytes[4] = 0xF8;
+            bytes[5] = 0xFF;
+            bytes[22] = 0x30; // FFF8 + 30 wraps to the valid table at 0028.
+            AssertNoDispatch(bytes);
+        }
+
+        [TestCase(1, 5, TestName = "CountedSearch_TruncatedTable")]
+        [TestCase(1, 1, TestName = "CountedSearch_SingleIteration")]
+        [TestCase(8, 0x0F, TestName = "CountedSearch_ClobberedCount")]
+        [TestCase(0, 0xBA, TestName = "CountedSearch_NoInitialCount")]
+        [TestCase(1, 0, TestName = "CountedSearch_ZeroCountWraps")]
+        [TestCase(15, 1, TestName = "CountedSearch_WrongStride")]
+        [TestCase(40, 0x28, TestName = "CountedSearch_TargetInsideTable")]
+        [TestCase(45, 0x70, TestName = "CountedSearch_InvalidLastTarget")]
+        [TestCase(8, 0x1F, TestName = "CountedSearch_ClobberedPointer")]
+        public void CountedSearch_RejectsUnprovenDispatch(int offset, byte value)
+        {
+            var bytes = CountedSearch16();
+            bytes[offset] = value;
+            AssertNoDispatch(bytes);
+        }
+
+        private void AssertNoDispatch(byte[] bytes)
+        {
+            BuildTest16(m => m.Db(bytes));
+            var proc = program.Procedures.Values[0];
+            Assert.That(proc.Statements.Select(s => s.Instruction).OfType<SwitchInstruction>(), Is.Empty);
+        }
+
         [Test]
         public void Scanx86NestedProcedures()
         {
diff --git a/src/Decompiler/Scanning/CountedLoopDispatch.cs b/src/Decompiler/Scanning/CountedLoopDispatch.cs
new file mode 100644
index 0000000000..373f4eb1d3
--- /dev/null
+++ b/src/Decompiler/Scanning/CountedLoopDispatch.cs
@@ -0,0 +1,174 @@
+#region License
+/*
+ * Copyright (C) 1999-2026 John Källén.
+ *
+ * This program is free software; you can redistribute it and/or modify
+ * it under the terms of the GNU General Public License as published by
+ * the Free Software Foundation; either version 2, or (at your option)
+ * any later version.
+ *
+ * This program is distributed in the hope that it will be useful,
+ * but WITHOUT ANY WARRANTY; without even the implied warranty of
+ * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
+ * GNU General Public License for more details.
+ *
+ * You should have received a copy of the GNU General Public License
+ * along with this program; see the file COPYING.  If not, write to
+ * the Free Software Foundation, 675 Mass Ave, Cambridge, MA 02139, USA.
+ */
+#endregion
+
+using Reko.Core;
+using Reko.Core.Code;
+using Reko.Core.Expressions;
+using Reko.Core.Lib;
+using Reko.Core.Operators;
+using Reko.Core.Types;
+using System.Collections.Generic;
+
+namespace Reko.Scanning
+{
+    // A search loop can bound a dispatch even when the pointer itself is never
+    // compared against a limit. On entry to iteration i, remaining = N - i
+    // and cursor = start + i * stride. Only the match edge reaches the jump.
+    internal static class CountedLoopDispatch
+    {
+        internal static TableExtent? TryRecover(Program program, IProcessorArchitecture arch,
+            Block dispatch, Address site, Expression target)
+        {
+            if (dispatch.Statements.Count != 0 || dispatch.Pred.Count != 1 || dispatch.IsSynthesized ||
+                arch.MemoryGranularity != 8 || arch.CodeMemoryGranularity != 8 ||
+                target is not MemoryAccess { DataType: PrimitiveType entry } mem)
+                return null;
+            var offset = mem.EffectiveAddress;
+            if (offset is SegmentedPointer seg)
+            {
+                if (arch.PointerType != PrimitiveType.SegPtr32 || site.Selector is not ushort cs ||
+                    seg.BasePointer is not Constant { IsValid: true } selector ||
+                    selector.ToUInt64() != cs || entry.Size != 2)
+                    return null;
+                offset = seg.Offset;
+            }
+            else if (site.Selector.HasValue || entry.Size != arch.PointerType.Size)
+                return null;
+
+            long displacement = 0;
+            if (offset is BinaryExpression { Left: Identifier, Right: Constant { IsValid: true } delta } add &&
+                add.Operator == Operator.IAdd)
+            {
+                offset = add.Left;
+                displacement = delta.ToInt64();
+            }
+            if (offset is not Identifier cursor || cursor.Storage is not RegisterStorage ||
+                cursor.DataType.BitSize != entry.BitSize || entry.BitSize is not (16 or 32 or 64) || entry.IsReal)
+                return null;
+
+            var header = dispatch.Pred[0];
+            if (header.IsSynthesized || header.Pred.Count != 2 || header.Succ.Count != 2 || header.Statements.Count == 0 ||
+                header.Statements[^1].Instruction is not Branch)
+                return null;
+            var latch = header.ElseBlock == dispatch ? header.ThenBlock : header.ElseBlock;
+            if (latch == dispatch || latch.Pred.Count != 1 || latch.Pred[0] != header ||
+                latch.Succ.Count != 2 || latch.ElseBlock == header || latch.Statements.Count == 0 ||
+                latch.Statements[^1].Instruction is not Branch back || back.Target != header ||
+                back.Condition is not BinaryExpression { Left: Identifier counter, Right: Constant zero } cond ||
+                cond.Operator != Operator.Ne || !zero.IsZero || counter.Storage is not RegisterStorage ||
+                counter.Storage.OverlapsWith(cursor.Storage))
+                return null;
+            var init = header.Pred[0] == latch ? header.Pred[1] : header.Pred[0];
+            if (init == latch || init.Succ.Count != 1 ||
+                !CheckUpdates(header, cursor, counter, advance: false) ||
+                !CheckUpdates(latch, cursor, counter, advance: true))
+                return null;
+            var start = InitialValue(init, cursor);
+            var count = InitialValue(init, counter);
+            if (start is null || count is null || count.ToUInt64() is < 2 or > ValueSetEvaluator.MaxTransferTableEntries)
+                return null;
+
+            var n = (int) count.ToUInt64();
+            var size = (ulong) (n * entry.Size);
+            var max = Bits.Mask(0, (int) cursor.DataType.BitSize);
+            var first = start.ToUInt64();
+            // Reject wraparound of either the cursor or the last byte read.
+            if (displacement < 0 || first > max - size || (ulong) displacement > max - first - (size - 1))
+                return null;
+            var table = site.NewOffset(first + (ulong) displacement);
+            var result = ReadTable(program, arch, site, table, entry, n, size);
+            if (result is null)
+                return null;
+            result.Index = new ExpressionEmitter().ISub(count, counter);
+            result.GuardInstrAddress = header.Statements[^1].Address;
+            return result;
+        }
+
+        // Validate the entire vector before publishing any accesses or CFG edges.
+        private static TableExtent? ReadTable(Program program, IProcessorArchitecture arch,
+            Address site, Address table, PrimitiveType entry, int n, ulong size)
+        {
+            var accesses = new Dictionary<Address, DataType>();
+            var targets = new List<Address>();
+            for (int i = 0; i < n; ++i)
+            {
+                var slot = table + i * entry.Size;
+                if (!program.TryCreateImageReader(arch, slot, out var reader) ||
+                    !reader.TryRead(entry, out var word))
+                    return null;
+                var address = site.Selector.HasValue
+                    ? site.NewOffset(word.ToUInt64())
+                    : arch.MakeAddressFromConstant(word, true);
+                if (!program.Memory.IsExecutableAddress(address) ||
+                    (address.Offset >= table.Offset && address.Offset - table.Offset < size))
+                    return null;
+                accesses.Add(slot, entry);
+                targets.Add(address);
+            }
+            return new TableExtent
+            {
+                Accesses = accesses,
+                Targets = targets
+            };
+        }
+
+        private static Constant? InitialValue(Block block, Identifier id)
+        {
+            for (int i = block.Statements.Count - 1; i >= 0; --i)
+            {
+                if (block.Statements[i].Instruction is not Assignment ass)
+                    return null;
+                if (ass.Dst == id)
+                    return ass.Src is Constant { IsValid: true } c && c.DataType.BitSize == id.DataType.BitSize ? c : null;
+                if (ass.Dst.Storage.OverlapsWith(id.Storage))
+                    return null;
+            }
+            return null;
+        }
+
+        private static bool CheckUpdates(Block block, Identifier cursor, Identifier counter, bool advance)
+        {
+            bool incremented = false;
+            bool decremented = false;
+            for (int i = 0; i < block.Statements.Count - 1; ++i)
+            {
+                if (block.Statements[i].Instruction is not Assignment ass)
+                    return false;
+                if (ass.Dst == cursor)
+                {
+                    if (!advance || incremented || ass.Src is not BinaryExpression { Right: Constant stride } add ||
+                        add.Operator != Operator.IAdd || add.Left != cursor || stride.ToUInt64() != (ulong) cursor.DataType.Size)
+                        return false;
+                    incremented = true;
+                }
+                else if (ass.Dst == counter)
+                {
+                    if (!advance || decremented || ass.Src is not BinaryExpression { Right: Constant one } sub ||
+                        sub.Operator != Operator.ISub || sub.Left != counter || one.ToUInt64() != 1)
+                        return false;
+                    decremented = true;
+                }
+                else if (ass.Dst.Storage.OverlapsWith(cursor.Storage) || ass.Dst.Storage.OverlapsWith(counter.Storage))
+                    return false;
+            }
+            return !advance || (incremented && decremented);
+        }
+    }
+}
```
