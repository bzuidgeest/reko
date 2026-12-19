# Library function recognition

Reko can name statically linked functions during scanning. Supply the signatures
that correspond to the target compiler, architecture and library version. Reko
keeps the function bodies and continues analyzing them. These files supply
names only. Use type metadata separately for prototypes and calling conventions.

## Manage signatures in Modern

Expand **Signatures** in the project tree. The **Global** node lists libraries
from the host’s configured folder, initially `signatures` beside `reko.dll`.
Choose **Tools → Options → Signatures** to change it for all clients using
that host. **Use default** restores the original location.

**Local** includes `.pat` and `.sig` files directly beside the `.dcproject`
file. Right-click **Local** to add an individual file or another folder.
The host searches additional folders and the global folder recursively.
Right-click an added folder or file to remove its reference. Files on disk
are left intact. For automatically found files, use **Disable for this project**.
This also works on global files without affecting other projects.

Save the project to keep extra paths, per-project exclusions and the discovery
option in the `.dcproject`. Paths are relative to the project when possible.
The global search root is a host preference. Explicit files take precedence
over local folders and then global folders when the same path occurs twice.
In recursive searches, subfolders named `DOS`, `Windows`, `Linux`, `x86` and
`x64` filter candidates by target. For a precise filter use, for example,
`platform=ms-dos/arch=x86-real-16`. Unclassified folders are searched for
all targets. PAT records contain no architecture ID.

Right-click **Signatures** and select **Refresh signature files** to check for
changes on disk. **Apply signatures and reanalyze** runs analysis using the
new settings. It asks for confirmation before replacing existing analysis
for all clients. Look for match counts or errors beside each file. A file
marked pending has yet to run, whereas zero matches means it ran. If two
libraries agree on a name, both can receive credit for the same procedure.

For a new project press **F5** after choosing libraries. Look for recognized
names in the Procedures filter and the generated C. A cached session keeps
its previous results until reanalysis.

## MCP and CLI

- Use `reko_list_signature_libraries` to see the paths, settings, match counts,
  errors, revision and whether a rescan is needed.
- Use `reko_edit_signature_library` with the session ID, current revision and
  one of `AddFile`, `RemoveFile`, `AddDirectory`, `RemoveDirectory`, `Enable`,
  `Disable`, `EnableDiscovery` or `DisableDiscovery`. Pass an absolute path for
  file and folder actions. Use `reko_save_project` to persist project settings.
  For previously analyzed projects use `reko_restart_analysis` followed by
  `reko_decompile` to regenerate the results.
- Use `reko_signature_directory` and `reko_set_signature_directory` to inspect
  and change the host preference. Supply the previous path as `expectedPath`.
  An empty new path restores the default.
- The standalone CLI reads local project settings and accepts repeatable
  `--signature` arguments. The Modern host's global directory only applies
  to clients using that host.

```sh
reko --signature runtime.sig --signature math.pat game.exe
```

## What qualifies as a match

By default, the scanner must have found a procedure at the module start.
To search for additional functions, right-click **Signatures** and select
**Discover procedures from exact patterns**. This optional pass scans
unclassified executable bytes for unique, non-overlapping, complete literal
patterns of at least 16 bytes with a single entry name. It excludes patterns
with wildcards, references, CRC-only regions and low byte diversity. Such
matches can still be false positives, so discovery is off by default.

The module must fit within the available segment bytes. Reko checks fixed
bytes, wildcards, the CRC16 block and any supplied tail bytes. It requires at
least eight fixed or CRC-covered bytes. Small stubs may remain anonymous.

Reko considers all libraries together. It preserves user and existing symbol
names, skips local labels and applies public names only at known procedure
entries. A reference can be verified against a direct call with a known target
name. Reko can use a newly recognized callee to identify a caller on a later
pass. Conflicts, unresolved data references, indirect calls and circular
dependencies can prevent recognition. A match is evidence from machine code,
not proof of the original source or types.

Supported formats include classic 32-byte FLIRT PAT records with a hex or
wildcard footer, and IDASGN versions 5–10 with uncompressed or zlib-compressed
trees. The binary reader handles prefixes up to 256 bytes with individual edges
up to 64 bytes. It checks processor IDs for x86, ARM, MIPS and PowerPC and skips
other processors. PAT files have no processor ID. IDASGN version 11 and DCC
files with the same extension are unsupported. For background see the
[Hex-Rays FLIRT overview](https://docs.hex-rays.com/core/flirt/concepts/ida-f.l.i.r.t.-technology-in-depth.md)
and [Lancelot's format readers](https://github.com/williballenthin/lancelot/tree/master/flirt).

## Generate PAT files from static libraries

Run the offline tool with Python 3 from the repository root. Choose a new
output file. The tool refuses to overwrite an existing one.

```sh
python3 src/tools/signatures/make_pat.py CLIB.LIB clib.pat
python3 src/tools/signatures/make_pat.py libmath.a math.pat
```

The generator supports conventional x86 and x64 COFF objects and archives,
x86 ELF relocatable objects and archives (requires Python package
`pyelftools`), and Intel OMF objects and paged DOS libraries using public
symbols, CODE segments, LEDATA and FIXUPP. It masks relocation fields,
calculates a CRC over the consecutive fixed bytes following the first 32
bytes, and emits the remaining bytes as a footer. The output is a text PAT
file. No IDA installation is required.

Use libraries with code and public symbols. Import-only libraries, LTO
bitcode, thin archives, iterated OMF code and unsupported relocation layouts
are outside this tool's scope. COFF and OMF records may include padding or
local code up to the next public symbol or segment boundary. Linker changes
can prevent an exact match. Test the patterns against a known build.

## Use Ghidra Function ID databases

Ghidra's database stores function fingerprints and relationships. A database
alone cannot recover the original bytes. The optional Ghidra script uses
Ghidra's Function ID service to match an analyzed program. It masks known relocation fields and
exports PAT records for **that binary**. Reko never launches Ghidra or runs a script
when loading metadata.

1. Open and analyze the target in Ghidra. For a packed executable, use an
   unpacked image comparable to the one Reko scans. Check the processor mode.
2. Add `src/tools/signatures` to the Ghidra Script Manager search paths.
   Run **ExportRekoFid.java**, choose a new PAT path, then select a compatible
   database such as one from the
   [DOS and Win16 collection](https://github.com/moralrecordings/ghidra-fidb-dos-win16/tree/main/fidb).
3. Attach the resulting PAT file to Reko as described above.

For multiple databases, use Ghidra's headless analyzer. This example uses a
new temporary project. Set `GHIDRA_HOME` to the installation directory.

```sh
work=$(mktemp -d)
"$GHIDRA_HOME/support/analyzeHeadless" "$work" RekoFid \
  -import "$PWD/game.exe" -deleteProject \
  -scriptPath "$PWD/src/tools/signatures" \
  -postScript ExportRekoFid.java "$PWD/game.pat" "$PWD"/fidb/*.fidb
```

The script was tested with Ghidra 12.0.4. It attaches missing databases for
the query and detaches those additions afterward. Existing databases must
be active. Only results from the selected paths are exported. The script
requires a single matching name and a contiguous body of 8 to 65,535 bytes
starting at the function entry. Different relocation values, different
function boundaries or unreachable code can reduce the number of matches
in Reko. A PAT file containing only `---` means there were no eligible matches.
PAT records contain code bytes. Check redistribution rights before sharing.

## Tests

```sh
python3 -B -m unittest discover src/tools/signatures
dotnet test src/UnitTests -c Release -p:Platform=x64 --filter 'FullyQualifiedName~FlirtTests'
dotnet test src/Modern/Tests -c Release --filter 'Name~Signature'
```
