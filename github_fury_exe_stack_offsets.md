# x86 real mode scanner confuses saved DS with a caller argument

On revision `c4629ca289`, scanning the DOS version of *Fury of the Furries*
`FURY.EXE` reports three errors in one VGA drawing routine. The Modern host
fails the scan. The CLI continues with incomplete blocks.

```text
0800:E10C: error: Can't add types of disjoint domains int16 and selector
0800:E192: error: Can't add types of disjoint domains int16 and selector
0800:E1A7: error: Can't add types of disjoint domains int16 and selector
```

## How the selector enters the addition

The addresses above identify scanner work items. The failing instructions
are `add di,[bp+0Ah]` at `0800:E186` and `0800:E1A7`. Two work items
reach the second instruction.

1. The caller pushes the stride from DX at `0800:DE5C`. It sets BP to SP
   at `DEAE` after pushing 14 bytes in total. The stride is at BP + 10.
2. `DEC7` loads AX with 0x6D32 and `DECA` copies AX to DS. The near call
   pushes two bytes, putting the callee's entry SP 16 bytes below the
   caller's entry SP.
3. The scanner clones the caller's state and resets SP for the callee.
   It leaves BP and the stack slot keys relative to the old SP.
4. The callee pushes BX and then saves DS at `E13B` or `E195`. The
   scanner records the selector at offset -4. The stale BP expression
   gives -14 + 10 = -4 for the stride as well.

| Location | Relative to caller entry SP | Relative to callee entry SP |
| --- | ---: | ---: |
| BP | -14 | +2 |
| Stride | -4 | +12 |
| Saved DS | -20 | -4 |

The simplified expression becomes `(di + 3) + selector(0x6D32)` or
`(di + 1) + selector(0x6D32)` after the byte stores. Combining those
constants triggers the exception in `IAddOperator.ApplyConstants`.
The selector is unrelated to the stride.

## Fix and reproduction

Rebase inherited stack slots and SP-relative expressions together when
establishing a procedure's initial state. Discard stack-relative facts
when the previous SP offset is unknown. The integer addition type checks
remain in place.

Run the synthetic tests without the game binary from the repository root.

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 --filter 'Name~RealModeCallerFrameSurvivesPushDs|Name~CalleeSaveDoesNotOverwriteCallerArgument'
```

For a sample run, use a fresh directory containing a copy of FURY.EXE
(SHA-256 `8f57c5c003415a15fc5ffc6152b87f5aeb54f4e8040b387e9b59196203bb18ec`).
Run `dotnet /path/to/reko.dll decompile FURY.EXE` and check the log and
`FURY.reko/FURY_0800.dis`. Both paths through `fn0800_E10C` should
retain their row advances and reach the return blocks at `E190` and
`E1B4`. The independent stack delta warning at `0800:1F38` remains.
