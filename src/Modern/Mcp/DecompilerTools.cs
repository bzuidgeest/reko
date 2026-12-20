using System.ComponentModel;
using ModelContextProtocol.Server;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

[McpServerToolType]
public sealed partial class DecompilerTools(HostClient client, SharedProjects projects)
{
    [McpServerTool(Name = "reko_list_sessions"), Description("List binary sessions owned by the connected Reko host.")]
    public Task<SessionInfo[]> ListSessions(CancellationToken cancellationToken) =>
        client.ListSessionsAsync(cancellationToken);

    [McpServerTool(Name = "reko_list_signature_libraries"), Description("List project and global FLIRT paths, enabled files, errors, match counts and whether analysis needs restarting.")]
    public Task<LibraryCatalog> ListSignatureLibraries(Guid sessionId, CancellationToken cancellationToken) =>
        client.GetLibrariesAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_edit_signature_library"), Description("Add or remove local directories or individual files, enable or disable a library for this project, or toggle procedure discovery. Use absolute paths. Save the project and restart analysis for changed inputs.")]
    public Task<SessionInfo> EditSignatureLibrary(Guid sessionId, long expectedRevision, LibraryEdit action,
        string? path = null, CancellationToken cancellationToken = default) =>
        client.EditLibraryAsync(new(sessionId, expectedRevision, action, path), cancellationToken);

    [McpServerTool(Name = "reko_signature_directory"), Description("Read the host's global FLIRT directory.")]
    public Task<SignatureDirectory> SignatureDirectory(CancellationToken cancellationToken) =>
        client.GetSignatureDirectoryAsync(cancellationToken);

    [McpServerTool(Name = "reko_set_signature_directory"), Description("Set the global FLIRT directory for all projects on this host. Pass the current path as expectedPath and an empty path to reset.")]
    public Task<SignatureDirectory> SetSignatureDirectory(string path, string expectedPath, CancellationToken cancellationToken) =>
        client.SetSignatureDirectoryAsync(new(path, expectedPath), cancellationToken);

    [McpServerTool(Name = "reko_save_project"), Description("Save a session as a .dcproject using the current revision. Assembler programs retain their source references, architecture and load address. Omit path to save to the session's project file; the session's own project file may be overwritten, but inputs of other sessions and the host session store cannot.")]
    public Task<SavedProject> SaveProject(Guid sessionId, long expectedRevision, string? path = null, CancellationToken cancellationToken = default) =>
        client.SaveProjectAsync(new(sessionId, path, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_edit_procedure"), Description("Edit a scanned procedure like the Windows Forms Edit Procedure dialog: name, C signature (its name wins), decompile flag and characteristics. Requires the current revision.")]
    public Task<SessionInfo> EditProcedure(Guid sessionId, Guid procedureId, string name, long expectedRevision, string? signature = null,
        bool decompile = true, bool allocator = false, bool terminates = false, bool isAlloca = false, string? varargsParser = null,
        CancellationToken cancellationToken = default) =>
        client.EditProcedureAsync(new(sessionId, procedureId, name, signature, decompile, allocator, terminates, isAlloca,
            varargsParser, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_mark_procedure"), Description("Mark a procedure entry point before decompilation finishes; after a scan the procedure is scanned immediately.")]
    public Task<SessionInfo> MarkProcedure(Guid sessionId, Guid programId, string address, long expectedRevision,
        string? architecture = null, CancellationToken cancellationToken = default) =>
        client.MarkProcedureAsync(new(sessionId, programId, address, architecture, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_mark_type"), Description("Mark a user global with a Hungarian-notation type (for example i32, pch or ab). An end address sizes arrays.")]
    public Task<MarkedItem> MarkType(Guid sessionId, Guid programId, string address, string type, long expectedRevision,
        string? endAddress = null, CancellationToken cancellationToken = default) =>
        client.MarkTypeAsync(new(sessionId, programId, address, endAddress, type, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_dump_memory"), Description("Format up to 64 KiB of memory as Reko's typed data dump.")]
    public Task<DumpText> DumpMemory(Guid sessionId, Guid programId, string start, string end, CancellationToken cancellationToken) =>
        client.DumpMemoryAsync(new(sessionId, programId, start, end), cancellationToken);

    [McpServerTool(Name = "reko_image_map"), Description("Classify the whole image as code ('c'), typed data ('d') or unknown ('u') cells of the given size.")]
    public Task<ImageMapView> ImageMap(Guid sessionId, Guid programId, long bytesPerCell, CancellationToken cancellationToken) =>
        client.GetImageMapAsync(new(sessionId, programId, bytesPerCell), cancellationToken);

    [McpServerTool(Name = "reko_close_session"), Description("Close a session for all clients and delete its cached host results. Input files are never deleted; save first to keep edits.")]
    public Task<SessionInfo> CloseSession(Guid sessionId, long expectedRevision, CancellationToken cancellationToken) =>
        client.CloseSessionAsync(new(sessionId, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_program_properties"), Description("Read a program's architecture, platform, processor and platform settings and selected values, heuristics, output policy, text encoding and on-load script.")]
    public Task<ProgramProperties> ProgramProperties(Guid sessionId, Guid programId, CancellationToken cancellationToken) =>
        client.GetProgramPropertiesAsync(new(sessionId, programId), cancellationToken);

    [McpServerTool(Name = "reko_find_references"), Description("Find code and data locations that point to an address, or to any of several addresses, in bounded pages. Results are rendered as code unless view selects Strings or Data.")]
    public Task<SearchPage> FindReferences(Guid sessionId, Guid programId, string address, int offset = 0, int count = 100,
        long? expectedRevision = null, string[]? addresses = null, SearchView view = SearchView.Default, CancellationToken cancellationToken = default) =>
        client.FindReferencesAsync(new(sessionId, programId, address, offset, count, expectedRevision, addresses, view), cancellationToken);

    [McpServerTool(Name = "reko_project_details"), Description("List project programs including assembler sources and load addresses, selected archive fragments, metadata (including FLIRT signatures) and script input files.")]
    public Task<ProjectDetails> ProjectDetails(Guid sessionId, CancellationToken cancellationToken) =>
        client.GetProjectDetailsAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_edit_project_input"), Description("Add or remove a binary or metadata file before analysis, or a trusted script whenever analysis is idle. Use kind Metadata for .pat and .sig FLIRT signatures. Adding scripts executes them on the host. Requires the current revision. Removal never deletes files.")]
    public Task<SessionInfo> EditProjectInput(Guid sessionId, ProjectInputKind kind, string path, bool add,
        long expectedRevision, CancellationToken cancellationToken) =>
        client.EditProjectInputAsync(new(sessionId, kind, path, add, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_imports"), Description("List a program's imported names, modules and addresses in bounded pages, sorted by Address, Module or Name. Ordinal imports show the name the dynamic linker resolves.")]
    public Task<ImportPage> ListImports(Guid sessionId, Guid programId, int offset = 0, int count = 200,
        long? expectedRevision = null, ImportSort sortBy = ImportSort.Address, bool descending = false, CancellationToken cancellationToken = default) =>
        client.GetImportsAsync(new(sessionId, programId, offset, count, expectedRevision, sortBy, descending), cancellationToken);

    [McpServerTool(Name = "reko_preview_resource"), Description("Decode a resource for display: images (BMP, ICO, PNG, GIF, JPEG), text and manifests, string and message tables, version information, icon groups, accelerators, menus and dialogs as RC listings, and WAVE audio details. Undecodable resources are Binary; read them with reko_read_resource.")]
    public Task<ResourcePreviewInfo> PreviewResource(Guid sessionId, Guid programId, Guid resourceId, long? expectedRevision = null,
        CancellationToken cancellationToken = default) =>
        client.PreviewResourceAsync(new(sessionId, programId, resourceId, ExpectedRevision: expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_open_binary"), Description("Open a recognized binary or Reko project at an absolute path on the host. Use reko_open_or_browse for archives. For a new binary supply an absolute unused .dcproject projectPath or accept the host default. Existing projects open directly. Output is written under outputDirectory.")]
    public async Task<SessionInfo> OpenBinary(string path, CancellationToken cancellationToken, string? projectPath = null) =>
        projects.Remember(await client.OpenAsync(new(path, ProjectPath: projectPath, ReuseProject: true), cancellationToken));

    [McpServerTool(Name = "reko_list_formats"), Description("List architecture and platform identifiers, option choices and model presets for reko_open_raw. This is a configuration catalog, not a certification of every installed plugin.")]
    public Task<FormatCatalog> ListFormats(CancellationToken cancellationToken) =>
        client.GetFormatsAsync(cancellationToken);

    [McpServerTool(Name = "reko_open_raw"), Description("Open a raw binary with explicit architecture, platform, load address and entry point. Use reko_list_formats for identifiers. Supply an unused absolute .dcproject projectPath or accept the host default.")]
    public async Task<SessionInfo> OpenRaw(string path, string architecture, string platform, string loadAddress,
        string entryPoint, CancellationToken cancellationToken,
        Dictionary<string, string>? processorOptions = null, Dictionary<string, string>? platformOptions = null, string? projectPath = null) =>
        projects.Remember(await client.OpenRawAsync(path, new(architecture, platform, loadAddress, entryPoint, processorOptions, platformOptions), cancellationToken, projectPath));

    [McpServerTool(Name = "reko_get_state"), Description("Get an atomic host snapshot, including instance ID, event cursor, session revisions, jobs and output metadata. Use this to attach or resynchronize.")]
    public Task<StateSnapshot> GetState(CancellationToken cancellationToken) => client.GetStateAsync(cancellationToken);

    [McpServerTool(Name = "reko_get_changes"), Description("Replay changes after a snapshot cursor. A changed host instance or expired cursor sets requiresSnapshot; fetch reko_get_state. Follow the returned sequence when paging.")]
    public Task<ChangeBatch> GetChanges(Guid instanceId, long afterSequence, int count = 200,
        int waitMilliseconds = 1000, CancellationToken cancellationToken = default) =>
        client.GetChangesAsync(new(instanceId, afterSequence, count, waitMilliseconds), cancellationToken);

    [McpServerTool(Name = "reko_get_procedure"), Description("Read paged C source for one procedure. Supply expectedRevision to avoid combining pages from different edits.")]
    public Task<ProcedureDetail> GetProcedure(Guid sessionId, Guid procedureId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetProcedureAsync(new(sessionId, procedureId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_rename_procedure"), Description("Rename one procedure and regenerate source/references. Prefer reko_rename_procedures for several names. Requires the current session revision; stale revisions are rejected. Do not automatically retry mutations.")]
    public Task<SessionInfo> RenameProcedure(Guid sessionId, Guid procedureId, string name, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.RenameProcedureAsync(new(sessionId, procedureId, name, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_edit_procedure_signature"), Description("Set one procedure signature and regenerate source. Prefer reko_edit_procedures for multiple signatures. Requires the current revision; invalid declarations and stale edits are rejected.")]
    public Task<SessionInfo> EditProcedureSignature(Guid sessionId, Guid procedureId, string signature, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.EditProcedureSignatureAsync(new(sessionId, procedureId, signature, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_set_analysis_options"), Description("Set supported host analysis options before a job starts. Options are shared and persisted.")]
    public Task<SessionInfo> SetAnalysisOptions(Guid sessionId, bool extractResources, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetAnalysisOptionsAsync(new(sessionId, new(extractResources), expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_memory_map"), Description("List mapped regions for a program, including access flags and address-unit size.")]
    public Task<MemoryRegionInfo[]> MemoryMap(Guid sessionId, Guid programId, CancellationToken cancellationToken) =>
        client.GetMemoryMapAsync(sessionId, programId, cancellationToken);

    [McpServerTool(Name = "reko_read_memory"), Description("Read up to 4096 bytes from a mapped byte-addressable region. Follow nextAddress; unmapped addresses and unsupported storage units produce explicit errors.")]
    public Task<MemoryChunk> ReadMemory(Guid sessionId, Guid programId, string address, int count = 256,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.ReadMemoryAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_search_memory"), Description("Search a program like the Windows Forms search commands. Text mode finds UTF-8 text or bytes using a hex: prefix; Pattern mode finds byte patterns with ? wildcards; Strings mode finds strings by character size, layout, minimum length and optional search areas (segment names and [begin-end] ranges); Unscanned lists fragments the scanner did not reach; Procedures lists all procedures. view renders details as Code, Strings or Data. Results are bounded and paged.")]
    public Task<SearchPage> SearchMemory(Guid sessionId, Guid programId, string query = "", int offset = 0, int count = 100,
        long? expectedRevision = null, SearchMode mode = SearchMode.Text, SearchView view = SearchView.Default,
        StringCharacters characters = StringCharacters.Ascii, StringLayoutKind layout = StringLayoutKind.NullTerminated,
        int minimumLength = 5, string? areas = null, CancellationToken cancellationToken = default) =>
        client.SearchMemoryAsync(new(sessionId, programId, query, offset, count, expectedRevision, mode,
            mode == SearchMode.Strings ? new(characters, layout, minimumLength, areas) : null, view), cancellationToken);

    [McpServerTool(Name = "reko_mark_procedures"), Description("Mark several addresses, such as search results, as procedure entries in one revision; before data flow analysis only.")]
    public Task<SessionInfo> MarkProcedures(Guid sessionId, Guid programId, string[] addresses, long expectedRevision, string? architecture = null,
        CancellationToken cancellationToken = default) =>
        client.MarkProceduresAsync(new(sessionId, programId, addresses, architecture, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_mark_types"), Description("Give several addresses the same Hungarian-notation type (for example i32, pch, ab) in one revision.")]
    public Task<SessionInfo> MarkTypes(Guid sessionId, Guid programId, string[] addresses, string type, long expectedRevision,
        CancellationToken cancellationToken = default) =>
        client.MarkTypesAsync(new(sessionId, programId, addresses, type, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_mark_strings"), Description("Type several addresses, such as string search results, as strings of the given character size and layout in one revision.")]
    public Task<SessionInfo> MarkStrings(Guid sessionId, Guid programId, string[] addresses, long expectedRevision,
        StringCharacters characters = StringCharacters.Ascii, StringLayoutKind layout = StringLayoutKind.NullTerminated,
        CancellationToken cancellationToken = default) =>
        client.MarkStringsAsync(new(sessionId, programId, addresses, new(characters, layout), expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_disassembly"), Description("Decode up to 200 instructions including user annotations and indirect jump flags at an architecture-specific address. Follow nextAddress to continue. Requires unchanged referenced inputs after host restart.")]
    public Task<DisassemblyPage> ReadDisassembly(Guid sessionId, Guid programId, string address, int count = 100,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetDisassemblyAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_call_hierarchy"), Description("After scanning, read direct callers and callees of one procedureId or externalName in a program. Follow a returned procedureId or use its name as externalName when the ID is null. Page each side with its own nextOffset and the same expectedRevision. Count is at most 200 per side.")]
    public Task<CallHierarchyPage> CallHierarchy(Guid sessionId, Guid programId, Guid? procedureId = null,
        string? externalName = null, int callerOffset = 0, int calleeOffset = 0, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetCallHierarchyAsync(new(sessionId, programId, procedureId, externalName, callerOffset, calleeOffset, count,
            expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_call_graph"), Description("Read a paged procedure call graph after scanning. Use reko_call_hierarchy for one procedure and its direct callers and callees.")]
    public Task<CallGraphPage> CallGraph(Guid sessionId, Guid programId, int offset = 0, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetCallGraphAsync(new(sessionId, programId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_resources"), Description("List resources exposed by the binary loader for a program.")]
    public Task<ResourcePage> ListResources(Guid sessionId, Guid programId, int offset = 0, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetResourcesAsync(new(sessionId, programId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_resource"), Description("Read resource bytes in bounded pages. Follow nextOffset until null.")]
    public Task<ResourceChunk> ReadResource(Guid sessionId, Guid programId, Guid resourceId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.ReadResourceAsync(new(sessionId, programId, resourceId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_scan"), Description("Scan a newly opened session without completing decompilation. Poll reko_get_job; procedures become available when scanning succeeds.")]
    public Task<JobInfo> Scan(Guid sessionId, CancellationToken cancellationToken) =>
        client.ScanAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_decompile"), Description("Start decompilation, or finish a successfully scanned session. Returns immediately; poll reko_get_job.")]
    public Task<JobInfo> Decompile(Guid sessionId, CancellationToken cancellationToken) =>
        client.DecompileAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_next_phase"), Description("Run the next Windows Forms analysis phase: scanning, data flow analysis, then type reconstruction and structuring. Returns immediately; poll reko_get_job.")]
    public Task<JobInfo> NextPhase(Guid sessionId, CancellationToken cancellationToken) =>
        client.NextPhaseAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_restart_analysis"), Description("Discard analysis results and return the session to its initial phase, keeping every user edit; edits are reapplied when the session is analyzed again. Requires the current revision.")]
    public Task<SessionInfo> RestartAnalysis(Guid sessionId, long expectedRevision, CancellationToken cancellationToken) =>
        client.RestartAsync(new(sessionId, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_procedure_code"), Description("Read a procedure's code as styled lines in pages of at most 5000: IR blocks after scanning or data flow analysis, structured C-like code after decompilation. Spans carry styles and navigation targets (addresses, procedures, blocks).")]
    public Task<ProcedureCode> ReadProcedureCode(Guid sessionId, Guid procedureId, int offset = 0, int count = 1000,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetProcedureCodeAsync(new(sessionId, procedureId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_globals_code"), Description("Read the typed global variables of the segment starting at segmentAddress as styled C declarations.")]
    public Task<CodeText> ReadGlobalsCode(Guid sessionId, Guid programId, string segmentAddress, int offset = 0, int count = 1000,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetGlobalsCodeAsync(new(sessionId, programId, segmentAddress, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_listing"), Description("Read the mixed code/data listing from an address: comments, procedure labels, disassembled code and memory dumps of data, at most 1000 lines. Follow nextAddress or previousAddress to page.")]
    public Task<ListingPage> ReadListing(Guid sessionId, Guid programId, string address, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetListingAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_control_flow_graph"), Description("Read a scanned procedure's control flow graph: blocks with their code and the edges between them.")]
    public Task<FlowGraph> ReadControlFlowGraph(Guid sessionId, Guid procedureId, long? expectedRevision = null,
        CancellationToken cancellationToken = default) =>
        client.GetFlowGraphAsync(new(sessionId, procedureId, ExpectedRevision: expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_code_view"), Description("Describe the Windows Forms combined code view of a program: the line counts of its whole-image listing and of its code pane (every procedure and typed global in address order, or only a segment's globals when segmentAddress is set).")]
    public Task<CodeViewInfo> CodeView(Guid sessionId, Guid programId, string? segmentAddress = null, long? expectedRevision = null,
        CancellationToken cancellationToken = default) =>
        client.GetCodeViewAsync(new(sessionId, programId, segmentAddress, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_code_view"), Description("Read at most 1000 styled lines of the Listing or Code pane of a code view.")]
    public Task<CodeText> ReadCodeView(Guid sessionId, Guid programId, CodePane pane, int offset = 0, int count = 200,
        string? segmentAddress = null, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetCodeViewLinesAsync(new(sessionId, programId, pane, offset, count, segmentAddress, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_locate_in_code_view"), Description("Find the listing line of an address and the corresponding code pane line.")]
    public Task<CodeViewPosition> LocateInCodeView(Guid sessionId, Guid programId, string address, string? segmentAddress = null,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.LocateInCodeViewAsync(new(sessionId, programId, address, segmentAddress, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_sync_code_view"), Description("Map a line of one code view pane to the corresponding line of the other pane, as the Windows Forms view synchronizes scrolling.")]
    public Task<CodeViewPosition> SyncCodeView(Guid sessionId, Guid programId, CodePane pane, int line, string? segmentAddress = null,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.SyncCodeViewAsync(new(sessionId, programId, pane, line, segmentAddress, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_declaration"), Description("Read the user declaration at an address: a procedure signature or name, or a global variable declaration.")]
    public Task<DeclarationInfo> GetDeclaration(Guid sessionId, Guid programId, string address, CancellationToken cancellationToken) =>
        client.GetDeclarationAsync(new(sessionId, programId, address), cancellationToken);

    [McpServerTool(Name = "reko_set_declaration"), Description("Declare a procedure (C signature or name) or, where no procedure starts, a C global variable at an address, as the Windows Forms Edit declaration command does. Requires the current revision.")]
    public Task<SessionInfo> SetDeclaration(Guid sessionId, Guid programId, string address, string text, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetDeclarationAsync(new(sessionId, programId, address, text, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_comment"), Description("Read the shared disassembly annotation or code comment at an address and its revision.")]
    public Task<CommentInfo> GetComment(Guid sessionId, Guid programId, string address, CancellationToken cancellationToken) =>
        client.GetCommentAsync(new(sessionId, programId, address), cancellationToken);

    [McpServerTool(Name = "reko_set_comment"), Description("Set or, with an empty text, remove the shared disassembly annotation or code comment at an address. Listings show it at once; decompiled code shows it after the analysis is restarted. Requires the current revision.")]
    public Task<SessionInfo> SetComment(Guid sessionId, Guid programId, string address, string? text, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetCommentAsync(new(sessionId, programId, address, text, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_set_block_label"), Description("Set or, with an empty label, remove the user label of a procedure block (a block id from reko_read_control_flow_graph or a block span). Requires the current revision.")]
    public Task<SessionInfo> SetBlockLabel(Guid sessionId, Guid procedureId, string blockId, string? label, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetBlockLabelAsync(new(sessionId, procedureId, blockId, label, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_diagnostics"), Description("Read session diagnostics and console text by output source. Filter severities independently. Targets identify program, address, procedure, block or project file and one-based line, including script stack frames.")]
    public Task<DiagnosticReport> ListDiagnostics(Guid sessionId, CancellationToken cancellationToken,
        bool errors = true, bool warnings = true, bool information = true) =>
        client.GetDiagnosticsAsync(new(sessionId, new(errors, warnings, information)), cancellationToken);

    [McpServerTool(Name = "reko_set_on_load_script"), Description("Change only a program's OllyScript and enabled flag while idle. Read reko_program_properties first. Save and reopen the project to run the enabled script on the host.")]
    public Task<SessionInfo> SetOnLoadScript(Guid sessionId, Guid programId, bool enabled, string? script, long expectedRevision, CancellationToken cancellationToken) =>
        client.SetOnLoadScriptAsync(new(sessionId, programId, enabled, script, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_create_script"), Description("Create a new .py file from Reko's Python event template and add it to an idle project. Supply a new absolute host path. Scripts execute on the host.")]
    public Task<SessionInfo> CreateScript(Guid sessionId, string path, long expectedRevision, CancellationToken cancellationToken) =>
        client.CreateScriptAsync(new(sessionId, path, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_write_script"), Description("Save and evaluate a trusted project script on the host while analysis is idle. Use the revision from reko_read_project_file. Restart analysis to repeat past events.")]
    public Task<SessionInfo> WriteScript(Guid sessionId, string path, string text, long expectedRevision, CancellationToken cancellationToken) =>
        client.WriteScriptAsync(new(sessionId, path, text, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_project_file"), Description("Read a project script or metadata file using the absolute path from reko_project_details, a diagnostic target or a stack frame. Lines are one-based.")]
    public Task<ProjectFileText> ReadProjectFile(Guid sessionId, string path, CancellationToken cancellationToken) =>
        client.ReadProjectFileAsync(new(sessionId, path), cancellationToken);

    [McpServerTool(Name = "reko_get_job"), Description("Read job state, progress and diagnostics. Completed jobs have output; failed jobs report errors.")]
    public Task<JobInfo> GetJob(Guid jobId, CancellationToken cancellationToken) =>
        client.GetJobAsync(jobId, cancellationToken);

    [McpServerTool(Name = "reko_cancel_job"), Description("Request cooperative cancellation. The engine stops at cancellation checks, not immediately.")]
    public Task<JobInfo> CancelJob(Guid jobId, CancellationToken cancellationToken) =>
        client.CancelJobAsync(jobId, cancellationToken);

    [McpServerTool(Name = "reko_list_procedures"), Description("List procedures after a scan or analysis, in pages of at most 200. Optionally filter names and addresses case-insensitively, keep only call-graph roots or leaves, and sort by address, name or segment.")]
    public Task<ProcedurePage> ListProcedures(Guid sessionId, int offset = 0, int count = 200,
        long? expectedRevision = null, string? filter = null, ProcedureFilter baseFilter = ProcedureFilter.All,
        ProcedureSort sortBy = ProcedureSort.Address, bool descending = false, CancellationToken cancellationToken = default) =>
        client.GetProceduresAsync(new(sessionId, offset, count, expectedRevision, filter, baseFilter, sortBy, descending), cancellationToken);

    [McpServerTool(Name = "reko_list_outputs"), Description("List decompiled output documents after successful analysis.")]
    public Task<OutputInfo[]> ListOutputs(Guid sessionId, CancellationToken cancellationToken) =>
        client.ListOutputsAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_read_output"), Description("Read a page of an output document. Offset and count are UTF-16 positions; count is at most 65536. Unicode surrogate pairs are kept intact, so pages can be shorter than count. Follow nextOffset until null.")]
    public Task<OutputChunk> ReadOutput(Guid sessionId, Guid outputId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.CallAsync<OutputChunk>("outputs.read", new OutputRequest(sessionId, outputId, offset, count, expectedRevision), cancellationToken);
}
