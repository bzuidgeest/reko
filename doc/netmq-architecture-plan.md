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

Implementation choices confirmed for this phase:

- Persist session snapshots, results, and edits automatically. Retain original
  input-file references instead of copying binaries.
- Keep exit-after-all-launched-frontends-close as the default. Provide an
  explicit keep-alive option with a known shared token.
- Use bounded change replay with atomic snapshot recovery, including after
  restart, rather than relying on best-effort notifications.

Phase 2 acceptance:

- Two clients observe the same revisions; a stale rename cannot overwrite a
  newer edit, and regenerated source uses the accepted name.
- A replay gap or changed host instance explicitly requires a new snapshot;
  clients reconnect without automatically retrying mutations.
- Procedure source, disassembly, and mapped memory are queried in bounded
  pages and displayed by the new GUI and MCP tools.
- Raw x86 formats and multi-program Reko projects use existing engine loaders,
  with isolated output and no frontend-specific engine dependencies.
- Restart preserves stable IDs, revisions, edits, and cached results.
  Missing/changed references and interrupted jobs produce explicit errors.
- Default frontend-exit behavior and explicit keep-alive are verified with
  real host/child processes.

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

Phase 2 is now implemented: atomic revisioned snapshots, a 1,024-change replay
window, reconnect/resynchronization, guarded procedure renames with regenerated
source, paged procedure/disassembly/memory views, raw and multi-program project
loading, automatic atomic persistence with input fingerprints, exclusive store
ownership, and explicit keep-alive. These workflows are exposed through both
MCP and the fresh docked GUI. No engine source APIs were changed.

The expanded integration suite has 20 cases, including actual restart,
replay-expiry, two-client edits, raw x86-32/x86-64, multiple programs, store
ownership/corruption, interrupted-job recovery, rendered source/disassembly/memory,
and real frontend lifecycle checks. All 20 pass in both Debug and Release, and
the complete modern solution builds in Release.

This is intentionally not a complete Windows Forms port. Syntax highlighting,
graphs, search, type/signature editing, full workflow parity, and overall
session-memory management remain future work. The host still requires an
existing command-line plugin runtime instead of a new packaging pipeline.
