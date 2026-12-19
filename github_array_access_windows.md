# Unsized search key arrays produce empty initializers and repeated warnings

## Reproduction

On revision `64a4890588`, decompile the DOS version of *Fury of the Furries*
`INTRO.EXE` (SHA-256 `74da0b2c2f0550c86416db75b1a7b570470d60d85fa8814685b6e7458450cb6d`).
The binary is omitted. After building Reko and its plugins, run the following
from the repository root with `INTRO_EXE` set to the input path.

```sh
runner="$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0/reko.dll"
work=$(mktemp -d)
cp "$INTRO_EXE" "$work/INTRO.EXE"
cd "$work" || exit 1
dotnet "$runner" decompile INTRO.EXE > run.log 2>&1
grep -E 'Expected sizes of arrays|Estimated length' run.log
grep -A10 'g_a1FAC' INTRO.reko/INTRO_0F2C.c
```

The scanner recovers the switch targets, but the C output contains an empty
initializer for `g_a1FAC[]`. The output writer reports “Expected sizes of
arrays to have been determined by now”. The CLI writes the products twice
because `StructureProgram()` already writes them. There are 14 distinct
affected addresses in this sample.

## Evidence at 0F2C:1FAC

The loop initializes BX to 1FACh and CX to seven. It loads a word from
CS:[BX], advances BX by two on a mismatch and retries while CX remains
nonzero. A match jumps through CS:[BX+0Eh]. A full search can therefore
read seven keys, from 1FACh through 1FB9h inclusive. The independently
validated target vector starts at 1FBAh. The two ranges meet exactly.

The loop may stop early. A count alone cannot establish a declaration.
For example, a search of three words starting at 0020h with a jump vector
at 0028h leaves room for a fourth word or padding.

## Changes

* Record a key range after validating the dispatch and checking that the
  header really loads through the cursor in the same address space.
* Combine normalized, scaled global array references across procedures by
  base address and element width. Constant indices and bounded, unit-step
  induction variables contribute possible index ranges. The combined range
  can contain gaps, so keep the longest supported prefix separately.
* For unsized integer globals, emit an estimated initializer only when a
  contiguous prefix covers the range, ends at the validated jump vector
  and fits in the reader. Preserve the inferred type. Report any gap or
  conflicting range for review. Unbounded pointers and unrelated nearby
  absolute loads do not extend the range.
* Avoid writing the same products again after structuring.

## Verification

The CLI emits a single estimate per affected address. Thirteen arrays have
seven elements and one at `0F2C:3B0E` has eight. The initializer at
`0F2C:1FAC` contains 0, 4, 8, 16, 32, 64 and 128. No target offsets
are included. The estimate describes the visible layout of this binary.
Aliasing, overlapping objects and code outside the analyzed image can
still invalidate assumptions about the original source declaration.

Synthetic regression tests require no game files.

```sh
dotnet test src/UnitTests/UnitTests.csproj -c Release -p:Platform=x64 \
  --filter 'Name~CountedSearch|FullyQualifiedName~GlobalDataWriterTests'
```
