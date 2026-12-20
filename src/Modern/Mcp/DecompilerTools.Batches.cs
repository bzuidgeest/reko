using System.ComponentModel;
using ModelContextProtocol.Server;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

public sealed record ProcedureRename(Guid ProcedureId, string Name);

public sealed partial class DecompilerTools
{
    [McpServerTool(Name = "reko_get_procedures"), Description("Read the first page of C source for 1–32 distinct procedure IDs in request order at one revision. Count is characters per procedure (max 8192). Continue individual results with reko_get_procedure at source.nextOffset.")]
    public Task<ProcedureDetail[]> GetProcedures(Guid sessionId, Guid[] procedureIds, int count = 4096,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetProcedureSourcesAsync(new(sessionId, procedureIds, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_rename_procedures"), Description("Prefer this for multiple function renames after decompilation. Pass 1–100 {procedureId, name} entries. Validates final names together (swaps allowed), regenerates source once and commits one revision. Review stale edits before retrying.")]
    public Task<SessionInfo> RenameProcedures(Guid sessionId, ProcedureRename[] renames, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.EditProceduresAsync(new(sessionId, renames.Select(r => new ProcedureBatchEdit(r.ProcedureId, r.Name)).ToArray(), expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_edit_procedures"), Description("After decompilation, set signatures and/or names for 1–100 procedures in one revision with one source regeneration. Supply one {procedureId, name?, signature?} per procedure. Signature is a C function declaration. Only name renames the procedure. Review stale edits before retrying.")]
    public Task<SessionInfo> EditProcedures(Guid sessionId, ProcedureBatchEdit[] edits, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.EditProceduresAsync(new(sessionId, edits, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_set_comments"), Description("Set 1–100 distinct program addresses' comments in one revision. Pass {address, text} entries. Empty text removes a comment. Listings update immediately. Restart analysis to incorporate comments into decompiled code.")]
    public Task<SessionInfo> SetComments(Guid sessionId, Guid programId, CommentEdit[] comments, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetCommentsAsync(new(sessionId, programId, comments, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_set_declarations"), Description("Set 1–100 {address, text} entries in one program and revision. Text is a C global declaration, function declaration or procedure name. Declare new procedures before data flow analysis. Regenerates completed procedure source at most once.")]
    public Task<SessionInfo> SetDeclarations(Guid sessionId, Guid programId, DeclarationEdit[] declarations, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetDeclarationsAsync(new(sessionId, programId, declarations, expectedRevision), cancellationToken);
}
