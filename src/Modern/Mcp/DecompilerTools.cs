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

    [McpServerTool(Name = "reko_memory_map"), Description("List mapped regions for a program, including access flags and address-unit size.")]
    public Task<MemoryRegionInfo[]> MemoryMap(Guid sessionId, Guid programId, CancellationToken cancellationToken) =>
        client.GetMemoryMapAsync(sessionId, programId, cancellationToken);

    [McpServerTool(Name = "reko_read_memory"), Description("Read up to 4096 bytes from a mapped byte-addressable region. Follow nextAddress; unmapped addresses and unsupported storage units produce explicit errors.")]
    public Task<MemoryChunk> ReadMemory(Guid sessionId, Guid programId, string address, int count = 256,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.ReadMemoryAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_read_disassembly"), Description("Decode up to 200 instructions at an architecture-specific address. Follow nextAddress to continue. Requires unchanged referenced inputs after host restart.")]
    public Task<DisassemblyPage> ReadDisassembly(Guid sessionId, Guid programId, string address, int count = 100,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetDisassemblyAsync(new(sessionId, programId, address, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_decompile"), Description("Start a decompilation job for a session. Returns immediately; poll reko_get_job. A session can be analyzed once.")]
    public Task<JobInfo> Decompile(Guid sessionId, CancellationToken cancellationToken) =>
        client.DecompileAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_get_job"), Description("Read job state, progress and diagnostics. Completed jobs have output; failed jobs report errors.")]
    public Task<JobInfo> GetJob(Guid jobId, CancellationToken cancellationToken) =>
        client.GetJobAsync(jobId, cancellationToken);

    [McpServerTool(Name = "reko_cancel_job"), Description("Request cooperative cancellation. The engine stops at cancellation checks, not immediately.")]
    public Task<JobInfo> CancelJob(Guid jobId, CancellationToken cancellationToken) =>
        client.CancelJobAsync(jobId, cancellationToken);

    [McpServerTool(Name = "reko_list_procedures"), Description("List procedures after successful analysis, in pages of at most 200.")]
    public Task<ProcedurePage> ListProcedures(Guid sessionId, int offset = 0, int count = 200,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.CallAsync<ProcedurePage>("procedures.list", new ProcedureRequest(sessionId, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_outputs"), Description("List decompiled output documents after successful analysis.")]
    public Task<OutputInfo[]> ListOutputs(Guid sessionId, CancellationToken cancellationToken) =>
        client.ListOutputsAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_read_output"), Description("Read a page of an output document. Offset and count are UTF-16 positions; count is at most 65536. Unicode surrogate pairs are kept intact, so pages can be shorter than count. Follow nextOffset until null.")]
    public Task<OutputChunk> ReadOutput(Guid sessionId, Guid outputId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.CallAsync<OutputChunk>("outputs.read", new OutputRequest(sessionId, outputId, offset, count, expectedRevision), cancellationToken);
}
