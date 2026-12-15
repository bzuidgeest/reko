# x86 real mode: missed return at a segment boundary truncates a caller and stalls structure analysis

## Summary

Decompiling the DOS version of *Fury of the Furries* `INTRO.EXE` reduces
`fn0B38_01A8` to a single call. Reko also emits the following warning during structure analysis.

```text
fn0B38_01A8: warning: Structure analysis stopped making progress, quitting. Please report this issue at https://github.com/uxmal/reko
```

The same problem occurs in the command-line decompiler and in a shared
Modern session. The scanner misses a far return in a nested callee. A
second issue in SSA cleanup leaves an unreachable loop in the caller's
control-flow graph.

## Environment and sample

- Reko 0.12.6.0, local checkout `b0b763f2777d6f8534fde4a4a1e7b9a6961590ed` before the attached changes
- Linux x86-64, .NET SDK 10.0.116, Release build
- `INTRO.EXE`, 51,819 bytes, MS-DOS x86 real mode, detected as LZEXE v0.91 / v1.00a
- SHA-256 `74da0b2c2f0550c86416db75b1a7b570470d60d85fa8814685b6e7458450cb6d`

The executable is omitted. The regression tests below reproduce both defects with synthetic inputs.

## Reproduce with the executable

1. Build the command-line runtime from the repository root. The commands below assume the Linux x64 Release layout.
2. Set `INTRO_EXE` to the absolute path of a matching sample. Run the following in a fresh directory for each comparison so previous output cannot affect the result.

```sh
dotnet build src/Drivers/CmdLine/CmdLine.csproj -c Release -p:Platform=x64
reko="$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0/reko.dll"
work=$(mktemp -d)
cp "$INTRO_EXE" "$work/INTRO.EXE"
(
    cd "$work" || exit 1
    dotnet "$reko" decompile INTRO.EXE > decompile.log 2>&1
    grep -F 'Structure analysis stopped making progress' decompile.log
    sed -n '/^[^/].* fn0B38_01A8(/,/^}/p' INTRO.reko/INTRO_0B38.c
)
```

3. Inspect the end of `INTRO.reko/INTRO_197E.asm` and the beginning of
   `INTRO.reko/INTRO_1984.asm`. Before the fix the scanner stops at
   `pop bp`. The next five bytes appear as data at `1984:0000`.

### Actual result

Reko generates only the following four lines for the function.

```c
void fn0B38_01A8(Eq_28 ds)
{
    fn135E_0EA6(ds, 0x00, 0x08);
}
```

### Expected result

Recognize the callee's return, retain the caller's continuation and
structure the reachable body through its final return. Structure analysis
should finish without reaching its iteration limit.

## Diagnosis

1. `fn0B38_01A8` calls `fn135E_0EA6`, which calls `fn197E_0002`.
   The latter's epilogue crosses a boundary created by the DOS loader.
   `197E:0060` and `1984:0000` identify the same linear address, `0x19840`.
   The executable memory continues across the boundary with
   `8B E5 5D 9D CB` (`mov sp,bp`, `pop bp`, `popf`, `retf`).
2. The scanner's current block range ends there. With no existing block
   at the next address, `FallenThroughNextBlock` fails to enqueue the
   continuation. The missing return leaves the procedure exit without a
   predecessor. Reko infers that the callee never returns, and that
   inference propagates through the call chain.
3. SSA transformation cuts the caller's continuation after the presumed
   terminating call. The old orphan cleanup starts with blocks having no
   predecessors. A disconnected loop still has internal predecessors,
   so the loop and its descendants survive.
4. In a trace of `StructureAnalysis.Execute`, the graph still contained
   85 regions at iteration 999. Only the entry region was reachable.
   The reduction pass traverses from entry but checks completion against
   the total region count. It therefore hit the 1,000-iteration guard.

## Proposed fix

- **Scanner** — In `BlockWorkitem.FallenThroughNextBlock`, enqueue a new
  fall-through block when a segmented address advances into a contiguous
  executable segment backed by the same memory area. Preserve the
  original CS:IP. A read-only, non-executable slice remains a boundary.
- **SSA cleanup** — In `SsaTransform.RemoveOrphanedBasicBlocks`, compute
  unreachable blocks by subtracting an entry-rooted depth-first traversal
  from the set of all blocks. Feed that set to the existing phi, statement,
  call-graph and edge cleanup. This also handles genuine non-returning calls
  followed by disconnected cycles.

The structure analysis warning and iteration limit are unchanged.

## Reproduce without the executable

Apply just the two test files from the patch below to a clean checkout.
The scanner test puts 16 one-byte increments before a far return and splits
the memory at the next paragraph. The SSA test follows a known terminating
call with a self-loop and a return. Run the focused tests, then apply the two
engine files and run them again.

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 \
  --filter 'Name~RealModeFallthroughAcrossSegmentBoundary|Name~RemovesDisconnectedLoop'
```

| Regression case | Original engine | Patched engine |
| --- | --- | --- |
| Executable continuation | Failed, no return edge | Passed, return at `0C00:0010` |
| Non-executable continuation | Passed, no return edge | Passed, no return edge |
| Disconnected loop after terminating call | Failed, exit retained a predecessor | Passed, only entry, call block and exit remain |

## Validation

The broader test run covered the scanner, analysis and structure namespaces.

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 \
  --filter 'FullyQualifiedName~Decompiler.Scanning|FullyQualifiedName~Decompiler.Analysis|FullyQualifiedName~Decompiler.Structure'
```

- **953 passed, 0 failed, 25 skipped** out of 978 cases, including all three focused cases.
- **Command line** — The generated function grew from 4 to 945 lines and ended with `return ax_2946;`. The only difference between the two decompilation logs was removal of the reported warning.
- **Modern host and MCP** — A fresh isolated host completed the same input. MCP returned 945 lines for the procedure, zero structure-progress warnings and zero omitted diagnostics.

The line count records the observed output for this build. The regression
tests check control flow directly. Other warnings from the sample remain.
The full repository suite and other operating systems were outside this validation.

## Patch

The diff includes both engine changes and both test files. Save the contents
of the block as `intro.patch`. On a clean checkout, use `git apply --check intro.patch`
before applying. For the test-first reproduction, use these commands separately
with the focused test run between them.

```sh
git apply --include='src/UnitTests/*' intro.patch
git apply --include='src/Decompiler/*' intro.patch
```

```diff
diff --git a/src/Decompiler/Analysis/SsaTransform.cs b/src/Decompiler/Analysis/SsaTransform.cs
index 9b467f5a4c..9eee3202cf 100644
--- a/src/Decompiler/Analysis/SsaTransform.cs
+++ b/src/Decompiler/Analysis/SsaTransform.cs
@@ -193,21 +193,13 @@ public void RemoveDeadSsaIdentifiers()
         /// </summary>
         public void RemoveOrphanedBasicBlocks()
         {
-            var orphans = ssa.Procedure.ControlGraph.Blocks
-                .Where(b => b.Pred.Count == 0 && b != b.Procedure.EntryBlock)
-                .ToHashSet();
+            // A terminating call can disconnect a whole loop. Its back edge
+            // still provides a predecessor even though entry can no longer reach it.
+            var cfg = ssa.Procedure.ControlGraph;
+            var orphans = cfg.Blocks.ToHashSet();
+            orphans.ExceptWith(new DfsIterator<Block>(cfg).PreOrder(ssa.Procedure.EntryBlock));
             if (orphans.Count == 0)
                 return;
-            var wl = WorkList.Create(ssa.Procedure.ControlGraph.Blocks.Except(orphans));
-            while (wl.TryGetWorkItem(out var item))
-            {
-                var allPredsOrphan = item.Pred.All(p => orphans.Contains(p));
-                if (allPredsOrphan && item != item.Procedure.EntryBlock)
-                {
-                    orphans.Add(item);
-                    wl.AddRange(item.Succ.Where(s => !orphans.Contains(s)));
-                }
-            }
 
             foreach (var stm in ssa.Procedure.Statements)
             {
@@ -226,7 +218,6 @@ public void RemoveOrphanedBasicBlocks()
                     stm.Instruction = new PhiAssignment(phi.Dst, newArgs);
                 }
             }
-            var cfg = ssa.Procedure.ControlGraph;
 
             foreach (var orphan in orphans)
             {
@@ -254,7 +245,6 @@ public void RemoveOrphanedBasicBlocks()
                     orphan.Procedure = null!;
                 }
             }
-            orphans.Count.ToString();
         }
 
         /// <summary>
diff --git a/src/Decompiler/Scanning/BlockWorkitem.cs b/src/Decompiler/Scanning/BlockWorkitem.cs
index ce2fbaf0bf..4252eb1867 100644
--- a/src/Decompiler/Scanning/BlockWorkitem.cs
+++ b/src/Decompiler/Scanning/BlockWorkitem.cs
@@ -214,8 +214,19 @@ public void SetAssumedRegisterValues(Address addr)
         private Block? FallenThroughNextBlock(Address addr)
         {
             var cont = scanner.FindContainingBlock(addr);
-            if (cont is null || cont == blockCur)
+            if (cont == blockCur)
                 return null;
+            if (cont is null)
+            {
+                // Relocations can split one real-mode image into overlapping segments.
+                // Keep the original CS:IP when execution falls into the next slice.
+                if (addr.Selector is null || addr <= ric!.Address ||
+                    !program.SegmentMap.TryFindSegment(ric.Address, out var current) ||
+                    !program.SegmentMap.TryFindSegment(addr, out var next) ||
+                    current.Address.ToLinear() + current.Size != next.Address.ToLinear() ||
+                    !next.IsExecutable || next.MemoryArea != current.MemoryArea)
+                    return null;
+            }
             return BlockFromAddress(ric!.Address, addr, blockCur!.Procedure, state);
         }
 
diff --git a/src/UnitTests/Decompiler/Analysis/SsaTransformTests.cs b/src/UnitTests/Decompiler/Analysis/SsaTransformTests.cs
index 36c8bb92ac..309ec835e0 100644
--- a/src/UnitTests/Decompiler/Analysis/SsaTransformTests.cs
+++ b/src/UnitTests/Decompiler/Analysis/SsaTransformTests.cs
@@ -3496,6 +3496,25 @@ def gbl
             AssertProcedureCode(expected);
         }
 
+        [Test]
+        public void Ssa_RemovesDisconnectedLoopAfterTerminatingCall()
+        {
+            var proc = Given_Procedure("main", m =>
+            {
+                m.Label("body");
+                m.Call("fn", 4);
+                m.Label("deadLoop");
+                m.BranchIf(m.Eq0(r1), "deadLoop");
+                m.Return();
+            });
+            Given_ProcedureFlow("fn", p => new ProcedureFlow(p) { TerminatesProcess = true });
+
+            When_RunSsaTransform();
+
+            Assert.AreEqual(0, proc.ExitBlock.Pred.Count);
+            Assert.AreEqual(3, proc.ControlGraph.Blocks.Count, "Only entry, body and exit should remain.");
+        }
+
         [Test]
         public void SsaFpuCallDefsShouldBeIds()
         {
diff --git a/src/UnitTests/Decompiler/Scanning/ScannerTests.cs b/src/UnitTests/Decompiler/Scanning/ScannerTests.cs
index ed4e85f657..38afe80f5e 100644
--- a/src/UnitTests/Decompiler/Scanning/ScannerTests.cs
+++ b/src/UnitTests/Decompiler/Scanning/ScannerTests.cs
@@ -391,6 +391,28 @@ public void Scanner_CallGraphTree()
             Assert.AreEqual(4, program.Procedures.Count);
         }
 
+        [TestCase(AccessMode.ReadExecute, 1)]
+        [TestCase(AccessMode.Read, 0)]
+        public void Scanner_RealModeFallthroughAcrossSegmentBoundary(AccessMode access, int expectedReturns)
+        {
+            BuildX86RealTest(m =>
+            {
+                m.i86();
+                for (int i = 0; i < 16; ++i)
+                    m.Inc(m.ax);
+                m.Retf();
+            });
+            var memory = program.SegmentMap.Segments.Values.Single().MemoryArea;
+            program.SegmentMap.AddSegment(new ImageSegment("next", Address.SegPtr(0x0C01, 0), memory, access));
+
+            scan.ScanImage();
+
+            var proc = program.Procedures.Values.Single();
+            Assert.AreEqual(expectedReturns, proc.ExitBlock.Pred.Count);
+            if (expectedReturns != 0)
+                Assert.AreEqual("0C00:0010", proc.ExitBlock.Pred.Single().Statements.Last().Address.ToString());
+        }
+
         [Test]
         public void Scanner_RepeatUntilBlock()
         {
```
