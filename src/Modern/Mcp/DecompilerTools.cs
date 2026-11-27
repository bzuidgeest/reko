using System.ComponentModel;
using ModelContextProtocol.Server;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

[McpServerToolType]
public sealed class DecompilerTools(HostClient client)
{
    [McpServerTool(Name = "reko_list_sessions"), Description("List binary sessions owned by the connected Reko host.")]
    public Task<SessionInfo[]> ListSessions(CancellationToken cancellationToken) =>
        client.ListSessionsAsync(cancellationToken);

    [McpServerTool(Name = "reko_save_project"), Description("Save a session as a .dcproject using the current revision. Omit path to save to the session's project file; the session's own project file may be overwritten, but inputs of other sessions and the host session store cannot.")]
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

    [McpServerTool(Name = "reko_program_properties"), Description("Read a program's architecture, platform, heuristics, output policy and on-load script.")]
    public Task<ProgramProperties> ProgramProperties(Guid sessionId, Guid programId, CancellationToken cancellationToken) =>
        client.GetProgramPropertiesAsync(new(sessionId, programId), cancellationToken);

    [McpServerTool(Name = "reko_find_references"), Description("Find code and data locations that point to an address, in bounded pages.")]
    public Task<SearchPage> FindReferences(Guid sessionId, Guid programId, string address, int offset = 0, int count = 100,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.FindReferencesAsync(new(sessionId, programId, address, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_project_details"), Description("List project programs, metadata and script input files.")]
    public Task<ProjectDetails> ProjectDetails(Guid sessionId, CancellationToken cancellationToken) =>
        client.GetProjectDetailsAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_edit_project_input"), Description("Add or remove a binary, metadata file or script before analysis. Requires the current revision. Removal never deletes files.")]
    public Task<SessionInfo> EditProjectInput(Guid sessionId, ProjectInputKind kind, string path, bool add,
        long expectedRevision, CancellationToken cancellationToken) =>
        client.EditProjectInputAsync(new(sessionId, kind, path, add, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_imports"), Description("List a program's imported names, modules and addresses in bounded pages.")]
    public Task<ImportPage> ListImports(Guid sessionId, Guid programId, int offset = 0, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetImportsAsync(new(sessionId, programId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_open_binary"), Description("Open a recognized binary or Reko project at an absolute path on the host. Referenced inputs are not copied; sessions, output and edits are persisted automatically.")]
    public Task<SessionInfo> OpenBinary(string path, CancellationToken cancellationToken) =>
        client.OpenBinaryAsync(path, cancellationToken);

    [McpServerTool(Name = "reko_list_formats"), Description("List configured architecture and platform identifiers for raw image loading. This is a configuration catalog, not a certification of every installed plugin.")]
    public Task<FormatCatalog> ListFormats(CancellationToken cancellationToken) =>
        client.GetFormatsAsync(cancellationToken);

    [McpServerTool(Name = "reko_open_raw"), Description("Open a raw binary with explicit architecture, platform, load address and entry point. Use reko_list_formats for identifiers.")]
    public Task<SessionInfo> OpenRaw(string path, string architecture, string platform, string loadAddress,
        string entryPoint, CancellationToken cancellationToken) =>
        client.OpenRawAsync(path, new(architecture, platform, loadAddress, entryPoint), cancellationToken);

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

    [McpServerTool(Name = "reko_rename_procedure"), Description("Rename a procedure and regenerate source/references. Requires the current session revision; stale revisions are rejected. Do not automatically retry mutations.")]
    public Task<SessionInfo> RenameProcedure(Guid sessionId, Guid procedureId, string name, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.RenameProcedureAsync(new(sessionId, procedureId, name, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_edit_procedure_signature"), Description("Set a procedure's C declaration and regenerate source. Requires the current revision; invalid declarations and stale edits are rejected.")]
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

    [McpServerTool(Name = "reko_search_memory"), Description("Search mapped byte-addressable memory for UTF-8 text or bytes using a hex: prefix. Searches are bounded and return address hits in pages.")]
    public Task<SearchPage> SearchMemory(Guid sessionId, Guid programId, string query, int offset = 0, int count = 100,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.SearchMemoryAsync(new(sessionId, programId, query, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_disassembly"), Description("Decode up to 200 instructions at an architecture-specific address. Follow nextAddress to continue. Requires unchanged referenced inputs after host restart.")]
    public Task<DisassemblyPage> ReadDisassembly(Guid sessionId, Guid programId, string address, int count = 100,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetDisassemblyAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_call_graph"), Description("Read a paged procedure call graph after successful analysis.")]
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
