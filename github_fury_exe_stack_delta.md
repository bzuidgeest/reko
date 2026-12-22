# Scanner copies a near return's stack delta into a non-returning DOS exit handler

Scanning the DOS version of *Fury of the Furries* FURY.EXE with Reko
0.12.6 produces this warning even after fixing the separate
[stack offset error](github_fury_exe_stack_offsets.md).

```text
0800:1F38: warning: Multiple different values of stack delta in procedure fn0800_1E48 when processing RET instruction; was 2 previously.
```

The scanner keeps the first value, so the file-loading routine ends up
with a two-byte stack delta. Its callers at 0800:05A8 and 0800:05DE
use PUSH CS followed by a near CALL. The successful path returns with
RETF at 0800:1F38, consuming four bytes for IP and CS.

## Diagnosis

1. Reko initially scans the block at 0800:072E as part of fn0800_2F32.
   When the scanner later recognizes the block as a separate procedure,
   it copies the original procedure's two-byte delta before examining
   which blocks move.
2. The new procedure ends with DOS INT 21h, AH=4Ch (terminate process).
   It has no edge to its procedure exit and no return address size.
3. File open, read and close failures in fn0800_1E48 jump to this handler
   at 0800:1EC9, 0800:1EDA and 0800:1EE3. CreateCallRetThunk propagates
   the spurious two-byte delta to fn0800_1E48 before the scanner reaches
   its four-byte RETF.

## Fix

Defer stack and FPU stack delta inheritance until PromoteBlockWorkItem
has identified the blocks to move. Only inherit when a moved block
reaches the original procedure's exit directly and the new procedure
has no valid parameter signature. Do this before repairing incoming
edges so tail calls see the correct values. Keep the existing warning
for conflicting returns.

## Reproduction and verification

Run the synthetic regression without the executable.

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 --filter 'Name~PromotedBlockInheritsStackDeltaOnlyWithReturn'
```

The test calls a routine with a conditional branch, then calls the branch
target directly. Before the fix a self-loop inherits two bytes. After the
fix it has no inferred delta (zero), while the returning case retains two.

For the sample check, run the rebuilt CLI in a fresh directory containing
FURY.EXE (SHA-256 `8f57c5c003415a15fc5ffc6152b87f5aeb54f4e8040b387e9b59196203bb18ec`).

```sh
dotnet /path/to/reko.dll decompile FURY.EXE > decompile.log 2>&1
rg 'stack delta|1F38' decompile.log
rg -A1 '^void fn0800_(072E|1E48)' FURY.reko/FURY_0800.dis
```

The warning disappears. The listing reports zero for fn0800_072E and
four for fn0800_1E48. Unrelated VGA segment warnings remain.
