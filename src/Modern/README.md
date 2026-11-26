# Process-hosted Reko

This is the new .NET 10 host and frontend foundation. It leaves the existing
drivers in place and references the existing Core and Decompiler libraries.
The [architecture plan](../../doc/netmq-architecture-plan.md) describes the
subsequent porting phases.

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

Use **Refresh** to see sessions opened by another client. Select an existing
session and choose **Decompile** to follow its job or load its completed results;
the UI does not automatically start a second analysis. **Cancel** requests
cooperative engine cancellation. **Reset Layout** restores the initial layout
and closes document tabs.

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
- `reko_decompile`, `reko_get_job`, `reko_cancel_job`
- `reko_list_procedures`, `reko_list_outputs`, `reko_read_output`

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
independent host.

The token protects attachment, not sandboxing: authenticated clients can read
binary files accessible to the host. NetMQ traffic is not encrypted; remote
connections are intentionally disabled.

## Ownership and current limits

- `Protocol`: versioned JSON contracts, stable IDs, errors, and paging.
- `Client`: async NetMQ requests with socket-per-call thread ownership, explicit
  timeouts, cancellation, and no automatic mutation retries.
- `Host`: serialized engine worker, sessions, jobs, diagnostics, isolated
  generated files, and frontend process startup.
- `Mcp`: stdio MCP tools calling the same NetMQ API.
- `Avalonia`: independent docked UI, with no engine project reference.
- `Tests`: real loopback NetMQ, MCP process, and headless Avalonia integration.

The first slice accepts absolute paths to recognized binary files. Reko project
files and raw images requiring architecture selection are not supported yet.
End-to-end tests verify ELF64 x86-64; other configured loaders/plugins have not
been certified through this host. There is one job per session; reopen a binary
to retry. Engine work is serialized, and cancellation is cooperative, not a
forced thread abort. Closing one frontend does not cancel other clients' jobs.

Sessions are in memory. With launched frontends, the host exits after all of
them exit; without launched frontends, stop it with Ctrl+C. Generated files
persist under the user's local application-data `Reko/Modern/sessions`
directory; override this with `--output-directory`. They are never deliberately
written beside the input binary. Debug engine test-generation files are also
isolated within the session directory.

Output limits are 16 MiB per file and 64 MiB per session. Procedure pages contain
at most 200 entries; output reads contain at most 65,536 UTF-16 characters.
Chunks keep Unicode surrogate pairs intact; always follow `nextOffset` rather
than adding the requested count. An offset in the middle of a pair, or count 1
when the next character requires a pair, produces `InvalidRange`.
There is no session eviction or overall memory quota yet. Results use job
polling; revisions, reconnect/resynchronization, push events, edits, syntax
highlighting, graphs, memory views, persistence, and full Windows Forms parity
remain later phases.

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
No desktop display is required for the tests.
