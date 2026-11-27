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

**Phase 3 is in progress, not complete.** Exposing a workflow as a button or
plain-text document does not establish Windows Forms functional parity.
The reference surface includes the Forms shell, its command routing, all panes,
context menus, dialogs, visualizers, and project lifecycle operations.

Logic that Windows Forms ran in the UI and that any frontend needs now runs in
the host or engine. The visualizers moved from `Reko.Gui` to
`Reko.Core.Visualizers`, and `HungarianParser` moved to `Reko.Core.Types`.
Image-map classification, typed data dumps, pointer following, type and
procedure marking, pattern search, instruction rendering with navigable
operands, signature validation, procedure filters and sorting, and staged user
edits are host operations available to every client.

The reference inventory was taken from the
[Forms shell](../src/UserInterfaces/WindowsForms/Forms/MainForm.Designer.cs),
[menu definitions](../src/Gui/decompiler-menus.xml),
[shell command routing](../src/Gui/Forms/MainFormInteractor.cs),
[low-level workspace](../src/UserInterfaces/WindowsForms/Controls/LowLevelView.Designer.cs),
[memory actions](../src/UserInterfaces/WindowsForms/LowLevelViewInteractor.cs),
[code actions](../src/UserInterfaces/WindowsForms/CombinedCodeViewInteractor.cs),
and the Forms pane, resource, search, procedure, and dialog implementations.

| Forms surface | Current Modern implementation | Remaining parity work |
| --- | --- | --- |
| Main workspace | Project/procedure tools on the left; document tabs centrally; Diagnostics, Find results, Call graph, Console below; floating panes; Forms File/Windows/Help menus including Save, Save As, Close project, New script, assembler input, Cascade/Tile (Dock MDI), Close All Windows, About; window title; light/dark/system themes; persisted window, full dock layout, pinned/floating tools, document mode and reopened documents | None for this surface (analysis restart is tracked under Analysis) |
| Project browser | Forms hierarchy: project inputs, program architecture/platform, segments with paged procedures and global variables, resources, imports, call graph and outputs; Enter/double-click activation; properties; program properties (platform, heuristics, output policy, on-load script); script editing; Load symbols; procedure context commands (go to address, what points here, call hierarchy, rename, signature, register values); recent inputs and file drop; add/remove of original and added binary, metadata and script inputs before analysis | None for this surface. Forms Create/Edit Segment commands discard their input and are intentionally not ported |
| Project save/load | Open Reko projects; revision-checked Save and Save As through ProjectSaver, including safe in-place overwrite that rebases pending edits and fingerprints; shared close that deletes host caches | Assembler sessions cannot be saved because the engine project loader lacks assembler inputs |
| Procedures | Paged list with host-side name/address filtering, root/leaf call-graph filters and address/name/segment sorting; segment column; source/memory/disassembly navigation; rename; Edit Procedure dialog (name, signature with host validation, decompile flag, characteristics, varargs parser); debug tracing `(D)`; what points here, call hierarchy and register values | Control-flow-graph documents (tracked under Graphs) |
| Memory View | One workspace per program: whole-image code/data/unknown map with zoom and location marker; addressed hex/text rows shaded by classification with procedure labels and mouse/keyboard byte-range selection; synchronized disassembly with links, architecture choice, PC-relative and base-instruction rendering; ASCII/code-data/heat-map visualizers; bounded pages with previous/next and back/forward history | None for this surface |
| Memory/disassembly editing | Copy (typed data dump), follow pointer, mark procedure entry, mark Hungarian types, edit signature at procedure starts, find selected pattern, text encoding; per-instruction register values and terminating call sites; all edits shared, persisted, saved and replayed at their analysis stage | Annotations (a no-op in Windows Forms), jump tables and declaration/comment editing in code views |
| Decompiled documents | Paged read-only C/header/disassembly documents | Syntax-colored spans, clickable references, code/CFG switching, comments, labels and declaration editing |
| Graphs | Clickable call-graph nodes and directed edges; keyboard navigation; accessible companion procedure list | CFG documents, graph layout/zoom, callers/callees-focused views |
| Resources/imports | Hierarchical loader resources and paged hex documents; imports address/module/name list with memory navigation | Image/audio/dialog/string-table previews, resource editors and import sorting |
| Search | Bounded UTF-8/hex search, paged results, F8/Shift+F8 navigation; full-project procedure name/address filtering; find what points here (pointer, call and jump references); Forms byte-pattern search | String discovery and additional search modes |
| Diagnostics/output | Address navigation, severity/location/message list and activity console | Diagnostic filters and additional code/file location navigators |
| Analysis | All-in-one decompilation or separate persisted scan and finish jobs; cooperative cancellation, resource extraction option | Restart and intermediate data-flow/type phases, additional program/processor/platform options |
| Types/dialogs | Raw-image settings and procedure C declarations | General types/structures/globals, segment editing, symbol sources, archives, assembler, preferences and key bindings |

Shared project data remains in the serialized host worker; documents, tree
expansion, navigation history, theme and docking state remain frontend-only.
Tests cover actual PE imports/resources, save/reopen with edits, failed-navigation
history, dock reset retaining memory documents, and bounded 1,024-byte views of
a 4 MiB input. These checks do not certify full desktop accessibility, graph
scaling, or Windows Forms parity. The pending cells remain Phase 3 requirements,
not features excluded by redefining the phase.
