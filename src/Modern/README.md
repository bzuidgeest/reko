# Process-hosted Reko

This is the new .NET 10 host and frontend foundation. It leaves the existing
drivers in place and references the existing Core and Decompiler libraries.
Phases 1 and 2 of the [architecture plan](../../doc/netmq-architecture-plan.md)
are implemented. Phase 3 is in progress; the plan contains the Windows Forms
surface inventory and the remaining functional/layout parity requirements.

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

### Graphviz for the Avalonia call graph

Call graph layout and its integration tests use [Graphviz](https://graphviz.org/download/)
with `dot -Tjson0`. The host, CLI and MCP can run independently of Graphviz.
Avalonia checks `REKO_GRAPHVIZ_DOT` (an executable path), then
`graphviz/bin/dot` or `graphviz/bin/dot.exe` beside the application, then the
system `PATH`. A system installation is enough for local development.

To bundle Graphviz 16.1.2, run the matching command from the repository root
**before** building or publishing Modern. Both scripts check SHA-256 digests
and stage the tool under `Avalonia/obj/graphviz/<rid>` for the build to copy.

- On Linux or macOS run `./src/Modern/build-graphviz.sh`. This compiles the
  [release source](https://graphviz.org/download/source/) with built-in layout
  plugins. Install a C/C++ toolchain, make, flex, bison, pkg-config, curl,
  tar, xz and shasum. An optional first argument supplies the local source
  archive for an offline build.
- For Windows x64 run `pwsh -File src/Modern/build-graphviz.ps1`. This stages
  the official Windows x64 ZIP's dot executable, DLLs and plugin configuration.
- For another target or a custom distribution pass
  `-p:GraphvizRoot=/absolute/path/to/bundle` when building or publishing.
  Use a dedicated redistribution directory with `bin/dot` or `bin/dot.exe`,
  its required libraries, plugins and license files. The entire directory
  is copied. The bundle must match the target OS and architecture.

The layout worker sends generated numeric node IDs, dimensions and edges to
one local process per graph refresh. Avalonia draws the returned geometry
and adds procedure names and addresses. Loading another page cancels obsolete
layout work. The worker stops the process after 60 seconds.

## Start or join a shared workspace

Build the engine and Modern solution first. In VS Code, run **Terminal > Run Task >
build Modern launch prerequisites** once and after changing engine plugins or
metadata. Start **Modern GUI (join or start shared host)** in Run and Debug,
or launch the GUI from the repository root.

```sh
dotnet src/Modern/Avalonia/bin/Release/net10.0/Reko.Modern.Avalonia.dll
```

You can start [MCP](#mcp) first, start the GUI first, or start both at once.
Leave `REKO_HOST_ENDPOINT` and `REKO_HOST_TOKEN` unset for automatic discovery.
The first client starts a detached host. Subsequent clients reuse it, including
after the first client exits. One host serves all projects in the selected store.

- The **Get started** window appears before the workspace. Select an open
  project, reopen a recent project, or open a binary, Reko project,
  raw image or assembler file. **Alt+S** searches both lists by name or path.
  Cancelling a file dialog returns here. **Continue without a project** opens
  an empty workspace. Closing the start window exits this GUI.
- Right-click an entry on **Get started** and choose **Remove from list**.
  Removing a recent project clears its history entry. Removing an open project
  hides it from this start window and future launches, and clears its matching
  recent entry. The files and host session remain available. Open the project
  again through **File > Open projects** to restore it to the start window.
- The project tree shows only projects you join or open in this window. Saved
  documents for the first selected project reopen after selection. Use
  **File > Open projects** to join another session at any time.
- When you open a binary, raw image, archive member or assembler file, choose
  where to save its new `.dcproject`. Cancelling leaves the input unopened.
  Opening an existing project skips that dialog. Selecting a project already
  open on this host keeps its session ID and edits. The project tree uses the
  project filename as its root. Navigation and layout stay local to each GUI.
- **File > Exit** disconnects just this GUI. **File > Close project** closes
  the session for everyone and removes its cached state. Save a project before
  closing it to retain its edits. See [shutdown](#persistence-and-lifecycle)
  for stopping the shared engine while keeping sessions.
- For host debugging, stop the background host first. Start **Modern shared
  host (foreground debugging)**, then start the GUI or MCP normally. The
  foreground host publishes the same registration and exits on Ctrl+C.

### Host discovery

The default store remains the current user's local application data under
`Reko/Modern/sessions`. A private sibling `hosts` directory holds one JSON
registration per normalized store path. It contains a random access token,
loopback endpoint, protocol version, PID, store and host instance ID.
Never share the registration. Unix permissions are 0700 on the directory
and 0600 on registrations. Windows uses a protected current-user ACL inherited
by registrations. Use a private, local filesystem for these directories.

Clients serialize discovery and startup with a per-store file lock. The
host separately holds the store's existing single-writer lease and publishes
its registration atomically after binding a free loopback port. Clients
check the process and protocol, then verify a fresh challenge signed with
the registered credential before sending authenticated requests. A stale
entry for a free store is replaced automatically. A live, incompatible or
unverified owner blocks startup. Stop that owner or attach explicitly.
Do not delete lock files while a host is running.

| Optional setting | Purpose |
| --- | --- |
| `REKO_ENGINE_DIRECTORY` | Complete command-line runtime for a new host. Defaults to the repository's x64 Release runtime. |
| `REKO_HOST_PATH` | Absolute path to `Reko.Modern.Host.dll` for another build layout. Defaults to the colocated host or sibling Host build of the same configuration. |
| `REKO_MODERN_HOME` | Private directory for the registry and default sessions. Set consistently across clients. |
| `REKO_PROJECTS_DIRECTORY` | Default parent for automatic project creation when no path is supplied. Defaults to `Reko Projects` in your home directory. Set this on the host. |
| `REKO_SESSION_DIRECTORY` | Select an existing or isolated store. All clients using this store must use the same path and registry. |

Use the same settings for shutdown. Existing hosts retain their loaded
engine until restarted. Independent stores are isolated. A client only
discovers the host for its configured store.

## Using the GUI

Choose **File > Open**, select a binary, and press **F5** to decompile. The host
owns the analysis; the Avalonia process only queries it. The new UI uses Avalonia
12 and Dock.Avalonia, with project/procedure, memory-segment, and resource tools
on the left; document tabs in the center; and Diagnostics, Find results, Call
graph, and Console below. C source is selected after analysis. Floating panes and read-only
source, header, disassembly, memory, and resource documents are supported.

The picker tracks available sessions. Edits to joined projects appear
automatically through change polling. **Refresh** also fetches a fresh snapshot.
When a shared host stops, the GUI waits for its replacement and resynchronizes
the projects still present in the store. Explicit connections continue using
their configured endpoint and token.

- **Actions** follows the Windows Forms phases. **Next phase** (F10) scans,
  then analyzes data flow, then reconstructs types and structures the code;
  **Finish Decompilation** (F5) runs the remaining phases in one job, and
  **Restart** returns the project to its initial phase. Restart closes the
  project's documents but keeps every user edit: the host replays the edits
  before the next scan. Other clients see the same phase and jobs. A failed or
  cancelled job is retried after **Restart**.
- Enter or double-click on a procedure opens the Forms combined code view once
  the program is scanned, positioned at that procedure. The left pane is the
  mixed code/data listing of the whole image (comments, procedure labels,
  disassembly and data rows). The right pane holds the code of every procedure,
  intermediate before decompilation and structured afterwards, or a control
  flow graph (**View control graph**; zoom with Ctrl+wheel, +, - and Ctrl+0).
  Global variable nodes open the same view with the segment's globals. Both
  panes are virtual documents that the host pages on demand, and scrolling
  either one scrolls the other, as in Forms. Click an underlined address or
  procedure to navigate. The context menu offers Open in new tab, Edit
  declaration (procedure signature or name, or a global variable where no
  procedure starts), Edit comment, Edit label, Copy and Text encoding. Comments
  appear in the listing at once, and in decompiled code after a restart.
  Structured code keeps its labels until the analysis is restarted. Generated
  C files are syntax colored.
- **Find results** works like the Forms search window for every search: text
  or hex bytes, byte patterns, **Find strings...** (character size, string kind,
  minimum length and search areas such as `.rdata, [00401000-00401FFF]`; recent
  areas are remembered), **Find all procedures**, **Show unscanned fragments**
  and **Find what points here**. Rows show program, address, type and details,
  colored by code/data classification. Select several rows (Ctrl/Shift+click)
  and use the context menu to view them as code, strings or data, mark
  procedure entries, mark a type, mark strings, or find what points to them.
  Enter opens an address in the Memory View and a procedure in its code view.
- Resource documents preview what the engine can decode: images, manifests
  and text, string and message tables, version information, icon groups,
  accelerators, menus and dialogs. The Hex tab shows the bytes, and **Save
  as...** writes the resource to a file. Click an Imports column header to sort
  by it; click again to reverse. Ordinal imports show the name the dynamic
  linker resolves.
- Expand programs in **Project** to browse segments and nested resource groups.
  Double-click an item or press Enter to open it; use **Load more resources**
  in the tree to append further pages. Imports open an address/module/name
  document whose entries navigate to memory.
- Expand **Signatures** in the project tree to inspect global and local FLIRT
  libraries. Place PAT or SIG files beside the project, or right-click **Local**
  to add files and search folders. Configure the global directory in **Tools >
  Options > Signatures**. Right-click **Signatures** to enable optional procedure
  discovery or reanalyze. See [library recognition](../../doc/library-signatures.md)
  for MCP, library generation and the Ghidra Function ID export script.
- Add binaries and metadata from **File** or the project context menu before
  analysis starts. Paths must be unique. Added binaries must match the project’s
  architecture and platform. Select an input and press Delete to remove it
  from the project without deleting its file. Alt+Enter shows properties.
- **File > New script file** creates a Python script from the Reko event
  template. **Add script file** opens an existing script. Both commands add
  the script to **Project > Scripts** and open its editor. Double-click to
  reopen a script, then press Save or Ctrl+S to write it. Metadata is read-only.
  Scripts can be created, added, edited or removed whenever analysis is idle,
  including after a failed job.
- **Only use trusted scripts and directories.** Scripts execute on the host.
  The host watches loaded project scripts and automatically evaluates external
  saves. Clean editors refresh. An unsaved draft is preserved if another
  editor changes the file, and saving over the other edit is blocked.
- Before analysis, project input changes rebuild the project and run load
  events. After analysis starts, changing a script replaces its handlers
  for future events and preserves existing results. Use **Actions > Restart**
  to run the load, scan and decompilation callbacks again as you advance.
  See **Console > Scripting** and **Diagnostics** for output and errors.
- To populate the analysis image from external files, subscribe to
  `program_initializing_memory`. It runs for each program before
  `program_decompiling`, signature matching and the program scan.
  For example, a DOS project can load a table and label a known entry point.

  ```python
  def initialize(program):
      if program.path.lower().endswith("demo.exe"):
          program.memory.load_file((0x1200, 0), "DATA/TABLE.BIN")
          program.memory.load_file((0x1300, 0), "DATA/CODE.BIN", offset=16, length=512)
          program.procedures[(0x1300, 0)] = "overlay_entry"

  reko.on.program_initializing_memory += initialize
  ```

  Relative paths start in the directory containing the input binary.
  `offset` selects the first file byte and omitting `length` reads to EOF.
  For decoded data use `program.memory.write(address, data)`. Both calls
  accept flat or segmented addresses, return the byte count and only
  modify the in-memory image during this event. Each write must fit one
  mapped byte-addressable segment. Unhandled initialization errors stop
  the scan. Restart analysis after changing an external file.
- **File > Open assembler file** assembles a source file for an architecture
  that provides an assembler; the dialog lists only those architectures. The
  default load address is `0C00:0000` for segmented architectures and `00100000`
  otherwise. **Save** and **Save As** store a project-relative reference to the
  source in a `.dcproject` file, along with its architecture, load address and
  program edits. Reopening the project assembles the current source, so keep
  the source file with the project and the assembler plugin installed.
- **File > Save** (Ctrl+S) writes edits to the project file. **Save As**
  (Ctrl+Shift+S) chooses a new file and redirects subsequent output there.
  **File > Open output folder** opens the current project's generated files.
  A session opened from
  a project may overwrite that file, which also folds pending input edits into
  it. Inputs of other open sessions and the host session store are never
  overwritten. Renamed procedures, signatures, register values and program
  properties are preserved.
- **File > Close project** prompts to save, then closes the session for every
  client and deletes its cached host results; input files are never deleted.
  Running analysis must be cancelled first.
- **Project** shows each program's architecture, platform, segments, resources,
  imports, call graph and output documents. Expanding a scanned segment loads its
  procedures in pages of 200 and a **Global variables** node when typed globals
  exist. Opening a procedure shows source (or disassembly after a scan);
  segments open the memory view. Open an architecture or platform node to
  inspect **Program properties**.
- **Program properties** edits processor options, platform settings, output file
  policy, scanning and analysis heuristics and the on-load OllyScript. Assembly
  output can include addresses, instruction bytes and canonical rendering.
  Changes are shared and saved in projects. After analysis starts, the on-load
  script remains editable while idle. Save and reopen the project to run the
  enabled OllyScript. Restart analysis to edit the other settings.
- **Load symbols** can detect a configured source, use a selected source or
  inspect an assembly installed in the host engine directory for a public
  `ISymbolSource` with a parameterless constructor. The bundled sources are
  placeholders. Loaded symbols are displayed in a document without changing analysis.
- **Edit > Structures** previews a declaration as you edit the field offsets,
  names, types and descriptions. Copy the preview before closing. As in Forms,
  structure drafts and **Create segment** / **Edit segment** in the project
  context menu leave the project unchanged. **Mark type** in memory and search
  results previews a Hungarian type before applying the shared edit.
- **File > Open** shows a tree for archives recognized by the engine. Choose
  a file to open it or browse a nested archive. The project retains
  the member path. The browser supports up to 16 nested archives and
  50,000 entries across 24 folder levels per listing.
- **Tools > Options** customizes fonts and colors for the browser, lists, memory,
  disassembly and code. **Tools > Key bindings** filters commands by window and
  name. Select a command and press a shortcut in the shortcut box. Both dialogs
  save settings locally on OK and support resetting to defaults.
- Procedure context menus in **Project** and **Procedures** provide Go to
  address, Find what points here (code and data references, shown in **Find
  results**), Show call hierarchy, Rename, Edit signature and Register values.
  Assumed register values are shared and saved in projects, but take effect only
  when the project is analyzed again; restarting analysis is not yet available.
- Drop local files onto the window or use **File > Recent projects** to reopen
  recent projects, including raw-image and assembler settings. The GUI saves its
  theme, window size and complete dock layout locally: pane sizes, tool
  placement, pinned tools, floating windows, MDI or tabbed document mode and
  open documents. Restored documents reload from the host; documents of closed
  sessions are dropped. Property snapshots are not restored.
- **Windows > Cascade / Tile Vertically / Tile Horizontally** switch documents
  to MDI windows and arrange them, as in Windows Forms. **Tabbed documents**
  returns to tabs; **Close All Windows** closes documents; **Reset layout**
  restores the default docking.
- **Help > About** shows the engine version and host details.
- Select a procedure and choose **Open source**. Its address also becomes the
  starting point for **View > Disassembly** and **View > Memory View**.
- The Procedures filter searches names and addresses across the entire project,
  not just loaded rows. Choose all, root or leaf procedures of the call graph,
  and sort by Address, Name or Segment (click again to reverse). Filtering and
  sorting run in the host, so pages of 200 stay consistent; use **More** for the
  next page.
- Procedure context menus provide Open source, Go to address, Disassembly, Edit
  signature (the Windows Forms Edit Procedure dialog), Rename, Find what points
  here, Show call hierarchy, Register values and Debug procedure decompilation.
  The dialog edits the name, C signature, decompile flag, the allocator,
  terminates and alloca characteristics, and the varargs parser. The host checks
  the signature as you type, and its name replaces the typed name. Traced
  procedures show `(D)`. Name and signature changes regenerate output after
  analysis. Characteristics, the decompile flag and tracing are saved and apply
  when the project is analyzed again. Edits made after a scan, but before
  finishing, apply to the finish step. Conflicting edits are rejected rather
  than silently overwriting another client's change.
- In the Memory tool, select a program and **Load memory map**, then select a
  region or enter an architecture-specific address.
- **Memory View** (Ctrl+M) is one workspace per program:
  - **Image map:** a whole-image strip of code (pink), typed data (blue) and
    unknown bytes, with the current location marked. Click it to navigate; `-`
    and `+` zoom.
  - **Hex/text view:** addressed rows shaded by the same classification, with
    procedure labels and text decoded in the program's text encoding. Select
    bytes with the mouse, Shift+click or Shift+arrow keys.
  - **Disassembly:** synchronized with the caret. Procedure labels appear,
    addresses and procedure names are links, and you can choose the
    disassembly architecture, PC-relative addresses and base instructions.
  - **Visualizer pane:** ASCII strings, code and data, or heat map. Click to
    navigate.
  - **Navigation:** Back, Forward, Go, and Previous/Next page; each page holds
    at most 1,024 bytes.
- Memory context commands are Copy (Ctrl+C, Reko's typed data dump), Go to
  address (follow the pointer at the selection), Mark procedure entry, Mark type
  (Ctrl+T, Hungarian notation such as `i32`, `pch` or `ab`, where arrays span
  the selection), Edit signature at a procedure start, Find selected pattern,
  Find what points here and Text encoding. Disassembly commands are Copy, Open
  in new window, Register values, Mark call as terminating, Edit annotation
  and Jump table.
  - **Edit annotation** (Ctrl+Shift+A) edits the same comment shown in the
    listing. Shift+Enter adds a line. Save empty text to clear it. MCP reads
    annotations through `reko_read_disassembly` or `reko_get_comment` and
    edits them with `reko_set_comment`.
  - For an indirect jump, choose **Jump table**, enter the table address,
    index register, entry size and count (1–1,024). Leave the base blank for
    architecture-specific code pointers or supply a base for signed offsets.
    **Preview** shows the destinations and their first instructions. **Save**
    records the resolved addresses in order, including duplicates. **Remove**
    restores automatic detection. Restart analysis after changing an already
    scanned jump.
  - MCP clients use `reko_get_jump_table` for the register choices and revision,
    `reko_preview_jump_table` to decode entries and `reko_set_jump_table` with
    a table containing `tableAddress`, `indexRegister`, `entrySize` (bytes)
    and `destinations` (address strings), or a null table to remove it.
  - Marking a procedure after a scan scans it immediately; before scanning it
    seeds the scan. It is unavailable after decompilation finishes because
    restarting analysis is not yet available.
  - Types, register values, call sites and text encodings are shared, saved in
    projects and replayed at the analysis stage where they were made. Register
    values and call sites apply to scanning, so they affect the next analysis.
- **Tools > Theme** switches between system, light and dark appearance.
- Search mapped byte-addressable memory for UTF-8 text or bytes (`hex:` prefix),
  or for Reko byte patterns from **Find selected pattern**.
  Ctrl+F opens the search tool; its Search button executes the query.
  Double-click or press Enter to open a result. F8 and Shift+F8 navigate forward
  and backward, loading the next page as needed. Each request scans at most
  64 MiB and returns pages of at most 200 hits.
- After scanning, **View > Call graph** shows the program's procedures and
  directed edges in pages of 200. Avalonia uses Graphviz `dot` through `ICallGraphLayout`
  to arrange callers above callees, route recursive calls and group connected
  procedures. Loading more nodes recalculates the layout including calls
  between pages. Select a node in the graph or procedure list to highlight
  callers in amber and callees in cyan. Click empty space to clear the focus.
  Drag empty space to pan. Use arrow keys to select nearby procedures, then
  press Enter or double-click to open source. Zoom with the slider, Ctrl+wheel,
  + or −. Ctrl+0 resets zoom.
- Choose **Show call hierarchy** from a procedure's context menu or the call
  graph, or use **View > Call hierarchy**. The navigator shows callers on the
  left, the current procedure in the middle and callees on the right. Each list
  loads independently with **More**. Double-click or press Enter to follow a
  caller or callee. Bold entries are unvisited. **Back** and **Forward** retrace
  your steps locally. Click the center procedure to open its source. External
  targets show their callers and have no local source. **Whole graph** returns
  to the program overview.
- Load resources exposed by the binary loader and open their bytes in a paged
  hexadecimal document. **Extract embedded resources during analysis** is a
  shared, revisioned analysis option.
- Edit the selected procedure's C declaration to update its return/parameter
  types, then regenerate output. Edits are revision checked and persisted.
- In **Diagnostics**, use **Filter** to choose errors, warnings and information.
  The selection is saved locally. Ctrl+A selects visible rows and Ctrl+C copies
  the severity, location and message. Double-click or press Enter to open memory
  at an address or jump instruction, view a procedure, block or statement in code,
  or open a project file at a reported line. **Stack trace** lists script frames.
  Frames outside project scripts and metadata are display-only.
- In **Console**, choose **Activity** for this workspace or an engine source
  such as **Scripting** for output shared with other clients.
- Source, procedure, disassembly, memory, and resource documents load bounded pages.
  Use **Load next page** or **More** in the procedure list to continue.
- **File > Open raw image** asks for architecture, platform, base address and
  entry point. It offers the same processor presets and platform choices as
  **Program properties**. For example, real-mode x86 has an 8087 emulation
  setting and AmigaOS offers Kickstart versions with library lists. PIC model
  selection requires the Microchip Crownking database. **File > Open** also
  accepts Reko XML project files.
- **Cancel** requests cooperative cancellation. **Reset Layout** restores the
  initial central layout while retaining its open document tabs.

## MCP

VS Code has a [workspace stdio configuration](../../.vscode/mcp.json)
for the **reko** server. Build first, then start the server from the MCP
client. For another stdio client, replace the absolute paths below.

```json
{
  "mcpServers": {
    "reko": {
      "command": "dotnet",
      "args": ["/absolute/path/to/reko/src/Modern/Mcp/bin/Release/net10.0/Reko.Modern.Mcp.dll"],
      "env": {
        "REKO_ENGINE_DIRECTORY": "/absolute/path/to/reko/src/Drivers/CmdLine/bin/x64/Release/net10.0"
      }
    }
  }
}
```

The adapter uses the official ModelContextProtocol SDK. Stdin and stdout
carry only protocol messages. Diagnostics go to stderr. Ask for project
choices in the conversation, never through the transport.

1. Call `reko_discover_projects` to see the verified host, projects and
   this adapter's selected session. Present the paths and IDs to the user.
2. Call `reko_select_session` with the chosen `sessionId`, or open a new
   project with `reko_open_binary`, `reko_open_or_browse`, `reko_open_raw`
   or `reko_open_assembler`. A successful open selects its session.
   Supply `projectPath` with the user's preferred absolute path for a new
   `.dcproject`. Existing files are protected against replacement at creation.
   Omit it when opening an existing project. For a new input with no path
   specified, the host creates a uniquely named folder and project under
   `REKO_PROJECTS_DIRECTORY`. Browsing an archive creates no project until
   an input is selected. The returned session and `reko_project_details`
   include `projectPath` and `outputDirectory`.
3. Pass the returned ID explicitly to session tools and use the current
   revision for edits. Each adapter tracks its own selection. Restarting it
   clears its selection and leaves the shared sessions intact.

### MCP tools

- `reko_discover_projects`, `reko_select_session`, `reko_shutdown_host`
- `reko_list_diagnostics`, `reko_read_project_file`
- `reko_create_script`, `reko_write_script`, `reko_set_on_load_script`
- `reko_host_info`, `reko_get_state`, `reko_get_changes`, `reko_list_sessions`
- `reko_open_binary`, `reko_open_or_browse`, `reko_save_project`, `reko_close_session`
- `reko_list_formats`, `reko_open_raw`, `reko_list_assemblers`, `reko_open_assembler`
- `reko_project_details`, `reko_edit_project_input`, `reko_program_properties`, `reko_set_program_properties`
- `reko_list_segments`, `reko_list_segment_procedures`, `reko_list_globals`, `reko_list_imports`
- `reko_list_symbol_sources`, `reko_list_symbol_classes`, `reko_load_symbols`
- `reko_check_type`, `reko_preview_structure`, `reko_mark_type`, `reko_mark_types`, `reko_mark_strings`
- `reko_list_text_encodings`, `reko_set_text_encoding`
- `reko_set_analysis_options`, `reko_scan`, `reko_next_phase`, `reko_decompile`, `reko_restart_analysis`, `reko_get_job`, `reko_cancel_job`
- `reko_code_view`, `reko_read_code_view`, `reko_locate_in_code_view`, `reko_sync_code_view`
- `reko_read_procedure_code`, `reko_read_globals_code`, `reko_read_listing`, `reko_read_control_flow_graph`
- `reko_get_declaration`, `reko_check_declaration`, `reko_set_declaration`, `reko_get_comment`, `reko_set_comment`, `reko_set_block_label`
- `reko_list_procedures`, `reko_get_procedure`, `reko_rename_procedure`, `reko_mark_procedure`, `reko_mark_procedures`
- `reko_get_procedure_settings`, `reko_edit_procedure`, `reko_check_signature`, `reko_edit_procedure_signature`, `reko_set_debug_trace`
- `reko_get_register_values`, `reko_set_register_values`, `reko_get_instruction_register_values`, `reko_set_instruction_register_values`
- `reko_get_jump_table`, `reko_preview_jump_table`, `reko_set_jump_table`
- `reko_get_call_site`, `reko_set_call_site`, `reko_find_references`
- `reko_list_outputs`, `reko_read_output`
- `reko_memory_map`, `reko_image_map`, `reko_read_memory`, `reko_dump_memory`, `reko_search_memory`, `reko_read_disassembly`
- `reko_call_graph`, `reko_call_hierarchy`, `reko_list_resources`, `reko_read_resource`, `reko_preview_resource`

### Working in batches

When investigating a group of related functions, use `reko_list_procedures`
to get IDs and a revision. Pass that revision as `expectedRevision` to
`reko_get_procedures` with 1–32 distinct `procedureIds`. It returns source
in request order. The per-procedure `count` defaults to 4,096 characters
and can be up to 8,192. For longer functions, continue individually with
`reko_get_procedure` using `source.nextOffset` and the same revision.

Each write takes `sessionId`, `expectedRevision` and 1–100 entries. Use one
entry per target. The two address-based commands also require `programId`.

| MCP tool | Array | Fields per entry |
| --- | --- | --- |
| `reko_rename_procedures` | `renames` | `procedureId`, `name` |
| `reko_edit_procedures` | `edits` | `procedureId` and either or both of `name` and `signature` |
| `reko_set_declarations` | `declarations` | `address`, `text` containing a global declaration, procedure name or function declaration |
| `reko_set_comments` | `comments` | `address`, `text` (empty removes the comment) |

Prefer one `reko_edit_procedures` call for related renames and C signatures.
The host validates the final names within each program, so two functions
can exchange names. A signature edit alone preserves the procedure name.
For example, after decompilation you can send this argument object with
IDs from your session.

```json
{
  "sessionId": "4d967867-e48d-4c7b-87aa-e1c21a533503",
  "expectedRevision": 18,
  "edits": [
    { "procedureId": "fab32eac-eb56-4fea-aba3-e7c821ef4f88", "name": "read_header" },
    { "procedureId": "4c10a041-fcae-4e16-bc5f-da7aa9544cb9", "name": "decode_frame", "signature": "int decode_frame(void)" }
  ]
}
```

The host checks the entire batch before applying it, regenerates source at
most once and publishes one revision for the changes. Use the returned
revision for the next batch. A stale revision or invalid entry rejects
the batch. Review the current state before retrying. Comments update
listings immediately and enter generated code on analysis restart. Global
declarations follow the same analysis rules as `reko_set_declaration`.

### Keeping clients synchronized

Use `reko_get_state` to attach to an existing Avalonia session. Read the
current settings and pass the returned revision as `expectedRevision` when
editing. A stale revision means another client changed the project. Read the
new state and review the change before submitting another edit.

After scanning, call `reko_call_hierarchy` with `sessionId`, `programId` and
`procedureId` to get the focus, callers and callees. For a target with a null
procedure ID, pass its name as `externalName` instead of `procedureId`.
External targets with the same name are grouped within the program. Each
side returns up to 200 entries. Use its `nextOffset` as `callerOffset` or
`calleeOffset` and pass the page's revision as `expectedRevision`.

For archives, call `reko_open_or_browse` with an absolute host path. If it
returns entries, append the chosen file's `fragment` to the `fragments`
array and repeat with the same path until the host returns a session.
`reko_project_details` reports the selected archive fragments for each program.

`reko_preview_structure` renders a draft from a name and a fields array.
Each field has a string offset, dataType, name and description. The preview
and symbol listings are transient. Segment layout is read-only. Avalonia
fonts, colors and shortcuts are local to the GUI.

For assembler projects, use `reko_open_assembler` and `reko_save_project` with
the current session revision. Reopen the saved `.dcproject` with
`reko_open_binary`. Each assembled program in `reko_project_details` includes
its source `path`, `assemblerArchitecture` and `assemblerLoadAddress`.

Use `reko_list_formats` to discover processor and platform settings before
`reko_open_raw`. For an existing program, read `reko_program_properties` and
pass its current revision and unchanged properties to `reko_set_program_properties`.
Both write tools accept `processorOptions` and `platformOptions` as maps of
setting names to string values, for example `{"Emulate8087":"false"}` on
`x86-real-16`. A model preset provides a map of values you can customize.
Omit a map to preserve existing settings on the same platform. The optional
`assemblyOutput` object on `reko_set_program_properties` accepts the booleans
`showAddresses`, `showBytes` and `renderCanonically`. The host validates choices
against its configuration. The effect of each choice depends on the processor
or platform plugin.

Use `reko_list_diagnostics` with a `sessionId` to read diagnostics and
`consoleOutput` by source, including before a job starts. The optional
`errors`, `warnings` and `information` flags default to true and apply only
to that request. The host retains up to 256 diagnostics and reports the
omitted count separately. It keeps the last 65,536 characters per console
source for up to 16 sources. Diagnostic targets supply IDs and addresses
for `reko_read_memory`, `reko_read_procedure_code` or `reko_locate_in_code_view`.
Use a file target's `path` or a stack frame's `projectPath` with
`reko_read_project_file`. Line numbers start at one.

Use `reko_create_script` with a new absolute host path ending in `.py`, or
`reko_edit_project_input` with kind `Script` to add or remove a file.
`reko_write_script` takes the text and the revision returned by
`reko_read_project_file`. Read `reko_program_properties` and pass its revision
to `reko_set_on_load_script` to change the OllyScript and enabled flag.

Scanning and decompilation return jobs immediately. Poll `reko_get_job` until
its state is `Completed`, `Failed`, or `Cancelled`. After a successful scan,
procedure pages, styled procedure code, listings and control flow graphs are
available; `reko_get_procedure` and generated outputs require completed
decompilation. Call `reko_next_phase` to run one Windows Forms phase,
`reko_decompile` to finish the remaining phases, and `reko_restart_analysis` to
start over while keeping user edits. `reko_search_memory` with mode
`Unscanned` lists unscanned fragments. Follow `nextOffset` when reading pages.

## Explicit endpoint and token attachment

Setting either connection variable bypasses discovery. In explicit mode the host accepts only `tcp://127.0.0.1:PORT`, defaulting to port 41417. Every
request requires a shared token. When launching frontends, the host generates a
random token and passes it privately through their environment.

For independently launched clients, set `REKO_HOST_TOKEN` to the same private
random value in each process. It must contain 1-128 characters and must not be
whitespace. An explicit host without launched frontends requires a token.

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
Use `--output-directory` to select another recovery store.

### Project files and generated output

Saving a new project as `Games/Intro.dcproject` gives it the following layout.

```text
Games/
  Intro.dcproject
  Intro.reko/
    01-INTRO.EXE/
      INTRO.h
      INTRO_0B38.c
      INTRO_0B38.asm
      resources/
    debug/
```

Each program gets a numbered directory to keep matching filenames separate.
The project records relative paths where possible. Closing a project preserves
its file and generated products. Save As copies cached text products to the
new location. Existing resources and debug files stay in the original folder.

The host restores project-backed sessions only. It skips entries without a
project path and leaves their files untouched. Startup does not recreate
generated files from cached results.

After you choose a project, Avalonia shows the workspace while it loads
project details and saved tabs. After a host restart the project tree uses
the loaded memory map and saved procedure addresses. It defers counting
inferred globals until you expand a segment. A segment can therefore show
an expansion arrow until Reko checks whether it has children.

The first request for exact segment counts, a code view or another view
that needs analysis can take longer while the host rebuilds the saved
analysis stage. Restoring such a tab can also trigger this work. Other
clients on that host reuse the rebuilt analysis for the same session.
The MCP segment list continues to request exact counts.

Input binaries are **referenced, not copied**. Their SHA-256 fingerprints,
including explicit project metadata and script inputs, are checked when a
restored session needs its engine reconstructed. Cached results remain readable
without those inputs, but procedure reconstruction, memory, disassembly and
edits produce `InputChanged` if a reference is missing or changed. Reopen the
input to analyze a new version. Loaded engine object graphs are reconstructed
lazily, not serialized into the wire protocol or eagerly reanalyzed at startup.
Completed scans are restored as scanned sessions; finishing them reconstructs
the scan from unchanged inputs before continuing.

Jobs that were queued or running when the host stopped are restored as failed,
with an explicit interrupted-job error. They are not silently resumed. Corrupt
or unsupported manifests fail startup rather than silently dropping sessions.
Older Phase 1 output directories without manifests are left alone.

The shared host stays alive when the last GUI or MCP adapter exits.
To stop it, use **File > Stop Reko host and exit**, the VS Code task
**stop Modern shared host**, or the following command.

```sh
dotnet src/Modern/Host/bin/Release/net10.0/Reko.Modern.Host.dll --shutdown
```

The command checks the registration and waits for the store to be released.
It never starts a host. For a custom store you can also pass
`--output-directory PATH`. MCP's `reko_shutdown_host` accepts the current
`instanceId` from discovery. Only request this on explicit user instruction.
Shutdown affects **all clients**. It interrupts jobs, preserves session
manifests and removes the registration. Starting a client again restores
persisted projects with the same IDs and a fresh host identity and token.

### Reload engine changes with clients open

1. Save any local drafts and let active jobs finish. Run **stop Modern shared
   host** in VS Code. Existing GUI windows wait for a host. Existing MCP
   adapters report that the host is unavailable. Neither starts a replacement
   while waiting.
2. Launch **Modern GUI (join or start shared host)** to build and start a
   detached host. To debug only the engine, launch **Modern shared host
   (foreground debugging)** instead. Both profiles build the Modern solution.
3. Existing GUI windows reconnect automatically. An existing MCP adapter
   verifies the new registration on its next tool call. Use
   `reko_discover_projects` to check the new instance ID and selection.
   Clients verify changed credentials before sending a request. In-flight
   requests interrupted by shutdown are never replayed automatically.
4. Saved analysis results survive the restart. To regenerate them with the
   changed engine, select the project, choose **Actions > Restart**, then
   **Finish Decompilation** (F5). This affects everyone using that project.

After updating frontend code, relaunch those frontends once to load the
new client library. Automatic rediscovery applies to subsequent host changes.

The legacy explicit launcher still accepts `--frontend avalonia` and
`--frontend mcp`. It exits with its children unless `--keep-alive` and a
private `REKO_HOST_TOKEN` are supplied. These explicit hosts are outside
automatic discovery. Stop them with Ctrl+C. Use direct client startup for
an independently running shared host.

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
assembler sources and Reko XML projects with multiple programs. Managed and native plugin
resolution uses the existing command-line bundle. End-to-end coverage includes
ELF64, raw x86-32/x86-64, and multi-program projects. The format catalog lists
configured identifiers, not a certification of every loader, native plugin,
script interpreter or architecture.

There is one active job per session; a completed scan can be followed by a
decompilation job. Reopen a binary to retry a failed or cancelled job. Engine work is serialized
and cancellation is cooperative, not a forced thread abort. Closing one frontend
does not cancel other clients' jobs while the host remains running.

Output limits are 16 MiB per file and 64 MiB per session. Procedure, call-graph,
import, and resource metadata pages contain at most 200 entries; output reads contain at
most 65,536 UTF-16 characters.
Memory reads contain at most 4,096 bytes and are restricted to byte-addressable
regions; disassembly pages contain at most 200 instructions. Unmapped addresses
and unsupported storage units produce explicit errors.
Chunks keep Unicode surrogate pairs intact; always follow `nextOffset` rather
than adding the requested count. An offset in the middle of a pair, or count 1
when the next character requires a pair, produces `InvalidRange`.
Memory search is limited to 64 MiB and 10,000 hits per request. Procedure
signature editing covers C function declarations, not arbitrary type-library or
global-data editing. Resources are shown as bytes rather than specialized image,
audio, or structured-resource previews. See the parity table in the
[architecture plan](../../doc/netmq-architecture-plan.md) for the remaining
Windows Forms work.
Native plugin deployment is still the existing engine bundle's responsibility.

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
frontend-exit policies. Phase 3 cases cover memory search, call-graph queries,
signature editing, resource APIs, persisted options/edits, and the docked UI
workflow; shortcut bindings and named controls support keyboard and accessibility.
Additional cases cover project save/reopen with edits, native PE imports/resources,
synchronized memory/history, and bounded paging over a 4 MiB input. Headless
checks do not replace desktop accessibility or full parity validation.
Shared host tests launch real background hosts and stdio adapters in private
temporary stores. They exercise both startup orders, simultaneous launches,
project selection, client disposal, stale registrations, shutdown and restore.
No desktop display is required.
