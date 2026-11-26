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

    [McpServerTool(Name = "reko_open_binary"), Description("Open an existing binary at an absolute path on the Reko host machine. The host may load architecture and loader plugins. Raw images and project files are not supported in this first slice.")]
    public Task<SessionInfo> OpenBinary(string path, CancellationToken cancellationToken) =>
        client.OpenBinaryAsync(path, cancellationToken);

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
    public Task<ProcedurePage> ListProcedures(Guid sessionId, int offset = 0, int count = 200, CancellationToken cancellationToken = default) =>
        client.GetProceduresAsync(sessionId, offset, count, cancellationToken);

    [McpServerTool(Name = "reko_list_outputs"), Description("List decompiled output documents after successful analysis.")]
    public Task<OutputInfo[]> ListOutputs(Guid sessionId, CancellationToken cancellationToken) =>
        client.ListOutputsAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "reko_read_output"), Description("Read a page of an output document. Offset and count are UTF-16 positions; count is at most 65536. Unicode surrogate pairs are kept intact, so pages can be shorter than count. Follow nextOffset until null.")]
    public Task<OutputChunk> ReadOutput(Guid sessionId, Guid outputId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, CancellationToken cancellationToken = default) =>
        client.GetOutputAsync(sessionId, outputId, offset, count, cancellationToken);
}
