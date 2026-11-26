# Reko process-hosted architecture and new Avalonia frontend

## Goals

- Keep the decompiler engine in its existing libraries, behind a new headless host.
- Make the host authoritative for sessions, analysis jobs, and decompiler output.
- Connect independent frontends through a versioned NetMQ API.
- Provide an MCP adapter and a fresh Avalonia/Dock frontend, rather than extending
  the existing Avalonia prototype.
- Use the Windows Forms UI as the reference for workflow and layout.
- Leave existing applications available and avoid unnecessary engine changes.

## New code organization

Use a separate `src/Modern` tree and solution for the host, wire contracts,
client library, MCP adapter, Avalonia application, and focused tests. Reference
the existing engine projects rather than copying their implementation.

## Phase 1: working vertical slice

1. Define explicit request/response DTOs, protocol versioning, stable session and
   job identifiers, structured errors, and an asynchronous client.
2. Implement a local headless NetMQ host with serialized engine access. Support
   opening a binary, starting decompilation, querying job status, retrieving
   output, and cancelling work where the engine supports it.
3. Establish a reliable engine bootstrap, including configuration, loaders,
   architecture plugins, diagnostics, and isolated output directories.
4. Implement a standards-based MCP adapter exposing that same workflow.
5. Scaffold a modern Avalonia application with Dock.Avalonia. Start with a
   Windows-Forms-inspired project/procedure explorer, central document area,
   output/diagnostics pane, and open/decompile commands.
6. Connect the new UI to the host and display real decompiler output. Do not
   expose live engine objects or UI control abstractions over the protocol.
7. Add host options to start either or both frontends, while also supporting
   independent attachment.
8. Validate the protocol, real binary decompilation, MCP workflow, and frontend
   build. Document reproducible commands and any verified limitations.

Phase 1 is a usable foundation, not a claim of feature parity with Windows Forms.
Its supported formats and cancellation semantics must be explicit.

## Phase 2: multi-client state and richer analysis

- Add project revisions, snapshot/resynchronization, and reliable change events.
- Add procedure navigation, disassembly, memory views, and lazy/paged queries.
- Support edits such as renaming symbols with stale-revision checks.
- Expand plugin/format coverage without frontend-specific engine dependencies.
- Add persistence, reconnect handling, and lifecycle policy for launched clients.

## Phase 3: Windows Forms workflow parity

- Port project browsing, procedure lists, decompiled/disassembly documents,
  diagnostics navigation, and analysis options.
- Add memory maps, call graphs, search, type editing, and resource viewing.
- Keep UI-only state in each frontend; keep shared project state in the host.
- Validate docking, keyboard navigation, accessibility, and large-project usage.

## Initial architectural constraints

- Bind to loopback by default; do not expose an unauthenticated remote service.
- Keep NetMQ sockets on their owning threads and use explicit timeouts.
- Run analysis away from the transport loop so clients remain responsive.
- Treat errors and diagnostics as data, never success-shaped fallbacks.
- Use request/response and job polling for the first slice. Introduce event
  delivery only alongside snapshot recovery; do not rely on lossy notifications.
- Keep MCP's external transport separate from the internal NetMQ protocol.
- Preserve upstream engine APIs unless an unavoidable limitation is demonstrated.

## Acceptance checks

- A client can open a supported binary, request decompilation, wait for a terminal
  job result, and retrieve actual decompiled output.
- Invalid inputs, unknown IDs, unsupported protocol versions, and analysis
  failures produce explicit errors.
- A second client can query host-owned state without creating its own engine.
- MCP exposes working tools backed by the host, not placeholder responses.
- The new Avalonia frontend builds, uses docking, and invokes the same workflow.
- Existing frontends and engine project structure remain in place.

## Implementation status

Phase 1 is implemented in the separate modern solution. It includes an
authenticated loopback NetMQ host, stable wire IDs, job polling and cooperative
cancellation, paged procedures/output, an official-SDK stdio MCP adapter, and a
fresh Avalonia 12/Dock.Avalonia shell. The host can launch either or both
frontends. Existing engine APIs and old frontends were not changed for this
architecture.

Eight integration cases cover explicit request errors, malformed parameters, protocol-version
rejection, two-client real ELF64 decompilation/output paging, standalone and
host-launched MCP workflows, Unicode-safe output paging, and actual headless
docked document rendering. All eight pass in both Debug and Release. See the
[build and usage instructions](../src/Modern/README.md).

This is intentionally not a complete Windows Forms port. Raw/project loading,
edits, revisions/events, persistence, richer navigation and views, syntax
highlighting, reconnect handling, and overall session-memory management remain
future work. The current host requires an existing command-line plugin runtime
instead of owning a new packaging pipeline.
