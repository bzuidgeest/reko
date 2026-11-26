# Process-hosted Reko

This is the new .NET 10 host and frontend foundation. It leaves the existing
drivers in place and references the existing Core and Decompiler libraries.
Phases 1 and 2 of the [architecture plan](../../doc/netmq-architecture-plan.md)
are implemented; full Windows Forms parity remains Phase 3.

## Build

Run these commands from the repository root:

```sh
# Build the existing engine/plugin/configuration bundle if not already built.
./build.sh

# Build the new host, both frontends, and integration tests.
dotnet build src/Modern/Reko.Modern.slnx -c Release
```

The host currently loads plugins and metadata from an existing .NET 10
command-line runtime. The examples use the Linux x64 Release output; another
complete runtime directory can be supplied with `--engine-directory` or
`REKO_ENGINE_DIRECTORY`. Merely building Core and Decompiler does not produce
the required plugin bundle.

## Launch the new GUI

```sh
dotnet src/Modern/Host/bin/Release/net10.0/Reko.Modern.Host.dll \
  --engine-directory "$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0" \
  --frontend avalonia
```

Choose **File > Open**, select a binary, and press **F5** to decompile. The host
owns the analysis; the Avalonia process only queries it. The new UI uses Avalonia
12 and Dock.Avalonia, with project/procedure tools on the left, document tabs in
the center, and diagnostics/output tools below. C source is selected after
analysis. Floating panes and read-only source, header, and disassembly documents
are supported.

Sessions and edits from other clients appear automatically through recoverable
change polling. The UI reconnects and resynchronizes after a host restart.
**Refresh** also fetches a fresh snapshot.

- Select an existing session to browse its completed results, or choose
  **Decompile** to follow its existing job. A second analysis is not started.
- Select a procedure and choose **Open source**. Its address also becomes the
  starting point for **View > Disassembly** and **View > Memory**.
- Edit the name in the Procedures pane and choose **Rename**. Conflicting edits
  are rejected rather than silently overwriting another client's change.
- In the Memory tool, select a program and **Load memory map**, then select a
  region or enter an architecture-specific address.
- Source, procedure, disassembly, and memory documents load bounded pages.
  Use **Load next page** or **More** in the procedure list to continue.
- **File > Open raw image** asks for architecture, platform, base address, and
  entry point. **File > Open** also accepts Reko XML project files.
- **Cancel** requests cooperative cancellation. **Reset Layout** restores the
  initial central layout while retaining its open document tabs.

## MCP

An MCP client can launch the host with `--frontend mcp`. For example, use this
stdio server configuration, replacing every `/absolute/path/to/reko` with the
repository location:

```json
{
  "mcpServers": {
    "reko": {
      "command": "dotnet",
      "args": [
        "/absolute/path/to/reko/src/Modern/Host/bin/Release/net10.0/Reko.Modern.Host.dll",
        "--engine-directory",
        "/absolute/path/to/reko/src/Drivers/CmdLine/bin/x64/Release/net10.0",
        "--frontend",
        "mcp"
      ]
    }
  }
}
```

Add another `--frontend avalonia` pair to start the GUI alongside MCP, sharing
the same host sessions. MCP owns stdin/stdout; host and adapter logs go to stderr.
The MCP adapter uses the official ModelContextProtocol SDK, not a custom
JSON-RPC substitute.

Tools:

- `reko_list_sessions`, `reko_open_binary`
- `reko_list_formats`, `reko_open_raw`
- `reko_get_state`, `reko_get_changes`
- `reko_decompile`, `reko_get_job`, `reko_cancel_job`
- `reko_list_procedures`, `reko_get_procedure`, `reko_rename_procedure`
- `reko_list_outputs`, `reko_read_output`
- `reko_memory_map`, `reko_read_memory`, `reko_read_disassembly`

Decompilation returns a job immediately. Poll `reko_get_job` until its state is
`Completed`, `Failed`, or `Cancelled`. Only completed jobs expose results. Follow
`nextOffset` when reading procedure pages or output chunks.

## Independently attached clients

The host accepts only `tcp://127.0.0.1:PORT`, defaulting to port 41417. Every
request requires a shared token. When launching frontends, the host generates a
random token and passes it privately through their environment.

For independently launched clients, set `REKO_HOST_TOKEN` to the same private
random value in each process. It must contain 1-128 characters and must not be
whitespace. A host without launched frontends requires an explicitly supplied
token:

```sh
# Set REKO_HOST_TOKEN securely before these commands.
export REKO_HOST_ENDPOINT=tcp://127.0.0.1:41417

dotnet src/Modern/Host/bin/Release/net10.0/Reko.Modern.Host.dll \
  --engine-directory "$PWD/src/Drivers/CmdLine/bin/x64/Release/net10.0"

# In another terminal with the same endpoint and token:
dotnet src/Modern/Avalonia/bin/Release/net10.0/Reko.Modern.Avalonia.dll
```

An MCP client can similarly launch
`src/Modern/Mcp/bin/Release/net10.0/Reko.Modern.Mcp.dll` with those environment
variables to attach to the existing host. Use a different endpoint/port for each
independent host, and a separate `--output-directory`: each state store has one
exclusive host owner.

The token protects attachment, not sandboxing: authenticated clients can read
binary files accessible to the host. NetMQ traffic is not encrypted; remote
connections are intentionally disabled.

## Revisions and recoverable changes

`reko_get_state` / `state.snapshot` returns an atomic metadata snapshot with a
host instance ID, event sequence, session revisions, jobs, and output metadata.
It does not embed source text or memory contents.

`reko_get_changes` / `state.changes` supports long polling and replay in pages
of at most 200 changes. Follow its returned `sequence`. The host retains the
last 1,024 changes. If the cursor has expired, is ahead of the host, or belongs
to a previous host instance, `requiresSnapshot` is true: discard that cursor,
fetch another snapshot, and continue from its instance ID and sequence. This
recovers authoritative state, not an unlimited historical audit log.

Renaming requires `expectedRevision`; an obsolete value produces
`StaleRevision`. Supply that same revision to procedure, output, memory and
disassembly page reads to avoid mixing results from different edits. Fetch a
new snapshot after a conflict and let the user decide whether to reapply the
edit. Mutations are never automatically retried after ambiguous timeouts.

The shared client library's `WatchStateAsync` reconnects with bounded backoff
and snapshot recovery. It reports disconnections explicitly. This is a
request/replay transport, not a lossy PUB/SUB notification channel.

## Persistence and lifecycle

Sessions, job outcomes, stable IDs, revisions, names, diagnostics and generated
results are saved automatically to atomically replaced per-session JSON
manifests in the host's local application-data `Reko/Modern/sessions` directory.
Use `--output-directory` to select another store. Generated files and Debug
test-generation output are isolated there, in per-session/per-program folders.

Input binaries are **referenced, not copied**. Their SHA-256 fingerprints,
including explicit project metadata and script inputs, are checked when a
restored session needs its engine reconstructed. Cached results remain readable
without those inputs, but procedure reconstruction, memory, disassembly and
edits produce `InputChanged` if a reference is missing or changed. Reopen the
input to analyze a new version. Loaded engine object graphs are reconstructed
lazily, not serialized into the wire protocol or eagerly reanalyzed at startup.

Jobs that were queued or running when the host stopped are restored as failed,
with an explicit interrupted-job error. They are not silently resumed. Corrupt
or unsupported manifests fail startup rather than silently dropping sessions.
Older Phase 1 output directories without manifests are left alone.

By default, a host with launched frontends exits after all of them exit; a host
without launched frontends runs until Ctrl+C. Add `--keep-alive` to retain a
host after launched frontends close. This option requires an explicitly supplied
`REKO_HOST_TOKEN`, so clients can reconnect instead of losing a random token.
It does not automatically restart crashed frontends.

An MCP application may forcibly terminate the server process it launched.
For a host whose lifetime must be independent of that MCP application, launch
the host separately and attach the MCP adapter using the shared endpoint/token.

## Ownership and current limits

- `Protocol`: versioned JSON contracts, stable IDs, revisions, change cursors,
  errors, and paging.
- `Client`: async NetMQ requests with socket-per-call thread ownership, explicit
  timeouts, cancellation, and no automatic mutation retries.
- `Host`: serialized engine worker, sessions, jobs, diagnostics, isolated
  generated files, and frontend process startup.
- `Mcp`: stdio MCP tools calling the same NetMQ API.
- `Avalonia`: independent docked UI, with no engine project reference.
- `Tests`: real loopback NetMQ, MCP process, and headless Avalonia integration.

The host accepts absolute paths to recognized binaries, explicit raw images,
and Reko XML projects with multiple programs. Managed and native plugin
resolution uses the existing command-line bundle. End-to-end coverage includes
ELF64, raw x86-32/x86-64, and multi-program projects. The format catalog lists
configured identifiers, not a certification of every loader, native plugin,
script interpreter or architecture.

There is one job per session; reopen a binary to retry. Engine work is serialized
and cancellation is cooperative, not a forced thread abort. Closing one frontend
does not cancel other clients' jobs while the host remains running.

Output limits are 16 MiB per file and 64 MiB per session. Procedure pages contain
at most 200 entries; output reads contain at most 65,536 UTF-16 characters.
Memory reads contain at most 4,096 bytes and are restricted to byte-addressable
regions; disassembly pages contain at most 200 instructions. Unmapped addresses
and unsupported storage units produce explicit errors.
Chunks keep Unicode surrogate pairs intact; always follow `nextOffset` rather
than adding the requested count. An offset in the middle of a pair, or count 1
when the next character requires a pair, produces `InvalidRange`.
There is no session eviction or overall memory quota yet. Syntax highlighting,
graphs, search, signature/type editing, richer memory presentation and complete
Windows Forms workflow parity remain Phase 3. Native plugin deployment is still
the existing engine bundle's responsibility.

## Validate

After building a complete engine bundle:

```sh
dotnet test src/Modern/Tests/Reko.Modern.Tests.csproj -c Release
```

Set `REKO_ENGINE_DIRECTORY` when using a different engine bundle. Tests fail
explicitly if that bundle is missing. They generate a small real ELF binary,
decompile it to C returning 42, retrieve it through a second client and both MCP
launch modes, and verify actual docked document rendering with Avalonia's
headless platform. Unicode paging is verified against real generated output.
Phase 2 cases verify stale-edit rejection, stable IDs and regenerated source,
exact replay expiry, raw formats and multiple programs, persistence and changed
input rejection, real reconnect/resynchronization, corrupt-store handling,
single-writer ownership, interrupted-job recovery, rejection of new jobs during
shutdown, rendered source/disassembly/memory views, MCP edits, and both
frontend-exit policies. All 20 cases pass in Debug and Release. No desktop display
is required for the tests.
