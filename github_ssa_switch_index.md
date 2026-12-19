# SSA elimination overwrites a switch index with its scaled table offset

## Impact

Reko recovers all 24 targets of a 16-bit indirect jump, then emits a switch
that selects the wrong case. At block `l0800_0A48` it also reports
`Non-integral switch expression`. The wrong value is already present before
type reconstruction. A cast at the switch would leave the error intact.

## Reproduction

Reproduced on Linux x86-64 with .NET SDK 10.0.116, Release, starting at
`714c8a47ae73daadfe54c62400c9adfabc8e0221`. The input is the DOS version
of *Fury of the Furries* `INTRO.EXE`, SHA-256
`74da0b2c2f0550c86416db75b1a7b570470d60d85fa8814685b6e7458450cb6d`.
The binary is omitted. A standalone synthetic regression is described below.

From the repository root, set `INTRO_EXE` to the input path. Run these
commands before and after the patch. No library signature files are needed.

```sh
dotnet build src/Drivers/CmdLine/CmdLine.csproj -c Release -p:Platform=x64 -p:SolutionDir="$PWD/src/"
runner="$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0/reko.dll"
work=$(mktemp -d)
cp "$INTRO_EXE" "$work/INTRO.EXE"
(
    cd "$work" || exit 1
    dotnet "$runner" decompile --debug-trace-proc fn0800_0979 INTRO.EXE > run.log 2>&1
    grep 'Non-integral switch' run.log
    grep -A5 '^l0800_0A48:' INTRO.reko/analysis_*_sr.txt INTRO.reko/analysis_*_dfa.txt
    grep -A4 '^l0800_0A48:' INTRO.reko/INTRO_0800.dis
    grep -B4 'switch (bx' INTRO.reko/INTRO_0800.c
)
```

## Actual and expected results

The routine at `0800:0979` loads a byte from a translation table with BH
cleared. It bounds the result before scaling it to index a table of words.

```asm
    mov bl,[bx+5285h]
    cmp bx,17h
    jbe dispatch
    jmp 0DD3h
dispatch:
    shl bx,1
    jmp word ptr cs:[bx+0E07h]
```

For input index 1 the machine reads the second word at `0800:0E09`,
targeting `0800:0A52`. The original C output uses `bx <<= 1` followed by
`switch (bx)`. It selects case 2, targeting `0800:0A9D`. Indices 12
through 23 even fall outside the generated case range after doubling.

## Diagnosis

Before SSA elimination, the trace has the correct data flow.

```text
bx_79 = CONVERT(bl_78, uint8, uint16)
branch bx_79 <=u 0x17 l0800_0A48
...
bx_83 = bx_79 << 1
switch (bx_79)
```

At the later join `l0800_0DD3`, one phi takes `bx_79` from the failed
bounds check and `bx_83` from several switch edges. Both variables are
live just after the shift. The previous copy insertion checked the phi
destination and individual inputs at the join but missed the overlap
between inputs earlier in the procedure. Web construction then gave
both values the same identifier. Type reconstruction also combined the
selector with unrelated uses of BX in a union.

## Fix

* Account for every incoming edge using a phi operand during liveness
  analysis, including multiple predecessors passing the same identifier.
* Before merging, check all candidate groups of SSA identifiers for
  overlapping lifetimes. Commit the whole merge only when safe.
* For a conflicting phi, capture each incoming value in a private temporary
  before the predecessor's terminator and assign the result at the join.
  Duplicate switch edges from one predecessor need one capture. A separate
  temporary per phi preserves simultaneous updates on loop back edges.
* Mark the input copies so type collection can propagate their types into
  the join without equating every incoming type. Ordinary assignments
  retain their previous type inference rules.

The structure analysis warning and the switch target recovery logic are
unchanged. The corrected C uses a `uint16` selector, computes the shifted
offset separately and switches on the original selector.

## Regression tests

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 \
  --filter 'FullyQualifiedName~WebBuilderTests|FullyQualifiedName~SsaLivenessTests'
```

`Web_PreserveUnscaledSwitchIndexAndBothPathsToJoin` constructs a guard,
a shift and a switch with two edges to the same join. It fails on the old
engine because the shift destination and selector are identical. It checks
the values reaching the join and the separation of their type classes.
Companion tests exercise parallel copies on a back edge and a safe merge
that needs no copies.

On the sample, all 24 ordered target slots were preserved, including
the three slots sharing one destination. The diagnostic disappeared.
The loop reference outputs also changed where a load or condition still
needed the value from before an increment or decrement.
