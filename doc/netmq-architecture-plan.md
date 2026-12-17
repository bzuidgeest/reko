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
fresh Avalonia 12/Dock.Avalonia shell. Either frontend can discover or start
a detached host through the current user's private per-store registry.
Startup is serialized, registrations are verified with a signed challenge,
and the existing store lease guards writes. All projects in one store share
the host. GUI and MCP selections are client-local. The shared GUI opens
with an empty workspace until the user joins or opens a project. Explicit
shutdown retains persisted sessions. Waiting clients leave the host stopped.
When a replacement registers, the GUI watcher and subsequent MCP requests
verify its identity and reconnect to the same store without replaying edits. Explicit endpoint/token attachment and host-launched
frontends remain available. Existing engine APIs and old frontends were not changed for this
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
The styled span capture of the Forms `TextSpanFormatter` is now
`Reko.Core.Output.StyledTextFormatter`, which the Forms formatter derives from.
The declaration, comment, and block-label rules of the Forms
`DeclarationFormInteractor`, `CommentFormInteractor`, and `BlockNameInteractor`,
including the anchor-address rule of the code view, are now
`Reko.Core.UserDeclarations`. The block traversal of `CfgGraphGenerator` is now
`Reko.Core.Graphs.ProcedureFlowGraph`. The Forms interactors call these shared
classes. The Forms call navigator and host share
`Reko.Core.Graphs.CallGraph.ReferencedProcedures` to find call targets in
instructions, including imported procedures. The host resolves direct callers
and callees for Avalonia and MCP in `callgraph.hierarchy`.
The `MixedCodeDataModel`/`NestedTextModel` layout of the combined code
view and its scroll synchronization run in the host (`codeView.*` requests), so
frontends only page and draw lines.
The search-result renderings of `AddressSearchResult` (`CodeSearchDetails`,
`DataSearchDetails`, `StringSearchDetails`) moved from `Reko.Gui` to
`Reko.Scanning`, and the Find strings dialog's criteria construction is now
`Reko.Scanning.StringFinderCriteriaFactory`. `SearchArea` parsing of
comma-separated segment lists was fixed (the comma was part of the name). The
`ViewImportsPane` sort order is now `Reko.Core.Loading.ImportReferenceComparer`.
Resource decoding is `Reko.Core.Loading.ResourceDecoder`; the Forms resource
editor uses it and now previews the PE loader's `BITMAP` and `ICON` types, which
its old `Windows.BMP`/`Windows.ICO` checks never matched. The host replaces the Forms decompiler phase pages with persisted
Next Phase, Finish, and Restart jobs.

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
| Main workspace | Standalone start window with searchable open and recent projects before the workspace opens. Open projects picker in File, with separate disconnect and host shutdown actions. MCP exposes discovery and session selection. Main icon toolbar with Open, Save, Restart, Next Phase and Finish Decompilation in Forms order, with shortcut hints and a phase-specific tooltip. Project toolbar with Collapse All and Edit Segment. Project/procedure tools on the left; document tabs centrally; Diagnostics, Find results, Call graph, Console below; floating panes; Forms File/Windows/Help menus including Save, Save As, Close project, New script, assembler input, Cascade/Tile (Dock MDI), Close All Windows, About; window title; light/dark/system themes; persisted window, full dock layout, pinned/floating tools, document mode and reopened documents | None for this surface |
| Project browser | Forms hierarchy: project inputs, program architecture/platform, segments with paged procedures and global variables, resources, imports, call graph and outputs; Enter/double-click activation; properties; program properties (platform, heuristics, output policy, on-load script); script editing; Load symbols; procedure context commands (go to address, what points here, call hierarchy, rename, signature, register values); recent inputs and file drop; add/remove of binary and metadata inputs before analysis and scripts whenever analysis is idle | None for this surface. See Types/dialogs for segment previews |
| Scripting | Forms enables New script file and Add script file whenever a project is loaded. Both commands, script editing and removal now work in Avalonia between analysis jobs, including after a scan, completion or failure. The host creates Python scripts from the engine template, watches loaded scripts for external changes, evaluates replacements and keeps existing analysis results. New handlers receive subsequent program events. Restart analysis to repeat earlier events. Program Properties also edits the on-load OllyScript independently of locked analysis options. MCP shares `reko_create_script`, `reko_edit_project_input`, `reko_read_project_file`, `reko_write_script`, `reko_program_properties` and `reko_set_on_load_script`. | None for the Forms scripting surface. Script mutations wait for the shared engine to be idle. |
| Project save/load | Create a .dcproject before publishing a new session. Avalonia asks for a destination and MCP accepts projectPath or uses the configured default. Project-relative .reko folders hold generated files per program. File > Open output folder and MCP outputDirectory expose the location. Revision-checked Save and Save As preserve edits. Close clears private cache data and keeps generated files. The engine saves assembler sources as project-relative `<asm>` entries with architecture, load address and user edits. Reopening reassembles the sources in program order. Avalonia and MCP use the same host operations, and `reko_project_details` reports assembler inputs. | None for this surface. Referenced sources and their assembler plugins must be available when reopening. |
| Procedures | Paged list with host-side name/address filtering, root/leaf call-graph filters and address/name/segment sorting; segment column; code/memory/disassembly navigation; rename; Edit Procedure dialog (name, signature with host validation, decompile flag, characteristics, varargs parser); debug tracing `(D)`; what points here, call hierarchy and register values; control flow graph in the code view | None for this surface |
| Memory View | One workspace per program: whole-image code/data/unknown map with zoom and location marker; addressed hex/text rows shaded by classification with procedure labels and mouse/keyboard byte-range selection; synchronized disassembly with links, architecture choice, PC-relative and base-instruction rendering; ASCII/code-data/heat-map visualizers; bounded pages with previous/next and back/forward history | None for this surface |
| Memory/disassembly editing | Copy (typed data dump), follow pointer, mark procedure entry, mark Hungarian types, edit signature at procedure starts, find selected pattern, text encoding; per-instruction register values and terminating call sites; declarations, comments and block labels from the code view. Modern adds a working Edit annotation command where Forms had a stub. Disassembly shows and copies the same annotations as the code listing. Avalonia and MCP can preview absolute pointers or signed offsets, assign an index register and save or remove an indirect jump’s ordered targets. The scanner uses these on the next scan. Edits are shared, saved in projects and replayed at their analysis stage. MCP exposes `reko_get_comment`, `reko_set_comment`, `reko_read_disassembly`, `reko_get_jump_table`, `reko_preview_jump_table` and `reko_set_jump_table`. | None for this surface. |
| Decompiled documents | Forms combined code view as host-side virtual documents of the whole program: the mixed code/data listing of the image map (comments, procedure labels, one line per instruction, 16-byte data rows) beside the code of every procedure and typed global in address order, or a segment's globals; both panes are paged on demand and scrolled in step by the Forms node-and-fraction mapping; engine-styled spans with clickable address/procedure links, mirrored selection, back/forward and address navigation; code/control-graph switching; Open in new tab, Edit declaration (validated live), Edit comment, Edit label, Copy, Text encoding; C-colored output files | None for this surface. A procedure split by data is shown once in the code pane, where Forms repeats it for each fragment |
| Graphs | Avalonia uses Graphviz `dot` through `ICallGraphLayout` for layered call graphs with routed arrows, recursive loops, separate connected groups, zoom, drag-to-pan, spatial keyboard navigation and a synchronized procedure list. Selection highlights callers and callees. The Forms-style three-column call navigator includes independently paged callers and callees, external targets, visited markers, Back/Forward and source navigation. MCP shares revision-checked queries through `reko_call_hierarchy`. Procedure control flow graphs have layered layout, loop edges, block code, zoom (Ctrl+wheel, +, -, Ctrl+0) and keyboard navigation along edges. | None for this surface |
| Resources/imports | Hierarchical loader resources; resource documents with an engine-decoded preview (BMP/ICO/cursor/PNG/GIF/JPEG images, manifests and text, string and message tables, version information, icon and cursor groups, accelerators, menus and dialogs as RC listings, WAVE audio details), a hex/ASCII tab and Save as; imports with address/module/name column sorting (click again to reverse), ordinal names resolved by the dynamic linker, and memory navigation | Resource editing (Windows Forms only views resources) |
| Search | One Forms-style results window for every search: bounded UTF-8/hex search, byte patterns, Find strings (character size, string kind, minimum length, search areas by segment or address range with a remembered area list), Find all procedures, Show unscanned fragments and Find what points here (one or several selected addresses); Program/Address/Type/Details columns colored by classification; View as code/strings/data; multi-selection Mark procedure entry, Mark type and Mark selection as strings, replayed like other edits; paged results with F8/Shift+F8 navigation; full-project procedure filtering | None for this surface |
| Diagnostics/output | Severity, location and message list with persisted Errors, Warnings and Information filters, multi-select, Copy and Select All. Enter or double-click opens the originating program’s memory or code at an address, jump instruction, procedure, block or statement. Script errors and stack frames open project files at the reported line. Console switches between workspace activity and host output by source. MCP shares filtered diagnostics, targets and console output through `reko_list_diagnostics` and reads project files through `reko_read_project_file`. Jump-table warnings open the editor at the jump. | None for this surface. |
| Analysis | Next Phase (scan, data flow, type reconstruction and structuring), Finish Decompilation and Restart run as persisted jobs with edit replay, cooperative cancellation and resource extraction. Program Properties and Open raw image share host-defined processor choices, model presets and platform settings, including 8087 emulation, PIC execution mode and AmigaOS Kickstart libraries. Program Properties also controls heuristics, output policy, assembly formatting and the on-load script. MCP reads and applies the same options through `reko_list_formats`, `reko_open_raw`, `reko_program_properties` and `reko_set_program_properties`. | None for this surface. Available choices and their effects depend on the installed engine plugins and device databases. |
| Types/dialogs | Raw-image settings; assembler input with architecture and load address; program properties; Edit Procedure; procedure and register-value dialogs; procedure C declarations and C global variable declarations from the code view; Hungarian type marking with live host preview in memory and search results; Structures editor with offset-sorted field and declaration preview; Create/Edit segment dialogs; Load symbols with automatic, configured or custom host-installed sources; nested archive tree selection with recent files and project save/reopen; Tools options for pane fonts and colors, searchable global and pane key bindings with local persistence and reset; text encoding; About | None for this surface. As in Forms, structure and segment drafts do not modify the project and loaded symbols are for display. The bundled symbol sources are placeholders |

The [MCP dialog tools](../src/Modern/Mcp/DecompilerTools.Dialogs.cs) use the
same host operations for archive selection, symbols, type and structure
previews, segment inspection, assembler input, program and procedure settings,
register assumptions, call sites and text encoding. Project edits use session
revisions. Avalonia appearance settings and shortcuts stay local.

Remaining Phase 3 work, collected from the table and the phase goals:

- Resources: resource editing. Windows Forms only views resources, so this is
  beyond parity; audio playback is also not offered.
- Validation: a desktop accessibility review with screen readers, full
  keyboard coverage of every pane and dialog, and large-project measurements
  on real binaries with many thousands of procedures, including graph scaling.

Shared project data remains in the serialized host worker; documents, tree
expansion, navigation history, theme and docking state remain frontend-only.
Tests cover actual PE imports/resources, save/reopen with edits, failed-navigation
history, dock reset retaining memory documents, and bounded 1,024-byte views of
a 4 MiB input. They also cover the Forms analysis phases with restart and edit
replay across host restarts, whole-program code views read completely and
synchronized in both directions (including by scrolling the real scroll
viewer), and a 262,144-line listing of a 4 MiB image served in bounded pages.
Graph tests cover off-page navigation, 210 callees, repeated calls, external
targets in a PE image, history, shared renames and MCP queries over stdio.
These checks do not certify full desktop accessibility, graph scaling, or
Windows Forms parity. The pending items remain Phase 3 requirements, not
features excluded by redefining the phase.
