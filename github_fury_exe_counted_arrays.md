# Array bounds lost when one countdown controls several pointers

On revision `6954f77124`, Reko recovers the loop in the DOS version of
*Fury of the Furries* at `0800:0970` but emits empty initializers for its
two source buffers and destination. Each receives the same diagnostic.

```text
1B53:01B2: warning: Array length unknown. No bounded references identified for this array.
```

## Reproduction

Set `FURY_EXE` to the DOS executable with SHA-256
`8f57c5c003415a15fc5ffc6152b87f5aeb54f4e8040b387e9b59196203bb18ec`.
With the Release CLI and plugins built, run from the repository root.

```sh
runner="$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0/reko.dll"
work=$(mktemp -d)
cp "$FURY_EXE" "$work/FURY.EXE"
cd "$work" || exit 1
dotnet "$runner" decompile FURY.EXE > run.log 2>&1
grep -E '1B53:(017C|01B2|01E8|01E9)' run.log
grep -A18 '^void fn0800_0970(' FURY.reko/FURY_0800.c
grep -A56 -E 'g_a(017C|01B2|01E8)\[' FURY.reko/FURY_1B53.c
```

The `CountedPointers_` tests in `Scanner.X86Tests.cs` exercise the pattern
with a short synthetic x86 program, so the game is optional.

## Evidence

ES holds 1B53h. The loop at 0800:0986 reads bytes through BX and SI,
writes one byte through DI, increments all three registers and uses LOOP
to decrement CX and branch while nonzero. CX starts at 36h (54).
The following offsets are inclusive.

| Register | Role | Bytes accessed in segment 1B53 | Next field |
| --- | --- | --- | --- |
| DI | Destination | 017C–01B1 | 01B2 |
| BX | First source | 01B2–01E7 | 01E8 |
| SI | Second source | 01E8–021D | 021E |

The first two ranges also coincide with the 108 bytes cleared by
REP STOSB in 0800:0953. Startup stores a separate word at 1B53:021E.

## Cause and change

The [earlier array fix](github_array_access_windows.md) collects scaled
index expressions and can corroborate an array end with a jump table.
Here the counter never appears in an address expression. The pointer
increments have no individual exit tests.

After linear induction variable discovery, the new analysis checks the
SSA definitions and back edges in a single-block loop. It requires a
positive constant count, a decrement by one and a branch on the updated
counter being nonzero. Each qualifying read or write uses the incoming
pointer value and advances by exactly one element per iteration. The
range must fit the address space and the mapped segment.

The output writer estimates the size only when the counted prefix covers
the full observed range and an independently recovered field starts at
its end. It keeps the original unsized type. The jump-table rule remains
available separately. A gap or a conflicting farther reference prevents
the new estimate.

## Verification

The CLI emits 54 initializer bytes for each of the three buffers and
reports the supporting boundary as information. The overlapping view at
1B53:01E9 still warns because this loop supplies no independent extent
for a pointer starting one byte into the second source.

Regression tests cover both reads, the write, a shorter count leaving a
gap, zero-initialized LOOP, a decrementing pointer and conflicting word
array references. The earlier INTRO.EXE jump-table estimates still appear.
