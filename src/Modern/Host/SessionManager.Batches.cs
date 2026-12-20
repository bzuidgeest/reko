using Reko.Core;
using Reko.Core.Hll.C;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private static void ValidateBatch<T>(T[]? items, int maximum = 100)
    {
        if (items is null || items.Length == 0 || items.Length > maximum || items.Any(item => item is null))
            throw new RequestException("InvalidBatch", $"Supply between 1 and {maximum} non-null items.");
    }

    private static RequestException DuplicateTarget(object target) =>
        new("DuplicateTarget", $"Specify {target} only once in the batch.");

    public Task<ProcedureDetail[]> GetProcedureSourcesAsync(ProcedureSourcesRequest request) => OnEngine(() =>
    {
        ValidateBatch(request.ProcedureIds, 32);
        ValidateRange(0, request.Count, 8192);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var byId = session.Procedures.ToDictionary(p => p.Id);
        var seen = new HashSet<Guid>();
        foreach (var id in request.ProcedureIds)
        {
            if (!seen.Add(id)) throw DuplicateTarget(id);
            if (!byId.ContainsKey(id))
                throw new RequestException("UnknownProcedure", $"Procedure {id} does not belong to this session.");
        }
        var engine = EnsureAnalyzed(session);
        return request.ProcedureIds.Select(id => RenderProcedure(session, engine, byId[id], 0, request.Count)).ToArray();
    });

    // Validate the final namespace, so a swap needs neither a temporary name nor a second revision.
    private static void CheckNames(Session session, Dictionary<(Guid Program, string Address), string> names)
    {
        if (names.Count == 0) return;
        var taken = session.Procedures.Where(p => !names.ContainsKey((p.ProgramId, p.Address)))
            .Select(p => (p.ProgramId, p.Name)).ToHashSet();
        foreach (var (target, name) in names)
            if (!taken.Add((target.Program, name)))
                throw new RequestException("DuplicateName", $"Another procedure in this program already has the name '{name}'.");
    }

    public Task<SessionInfo> EditProceduresAsync(EditProceduresRequest request) => OnEngine(() =>
    {
        ValidateBatch(request.Edits);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var byId = session.Procedures.ToDictionary(p => p.Id);
        var seen = new HashSet<Guid>();
        var names = new Dictionary<(Guid, string), string>();
        var edits = new List<StagedEdit>();
        foreach (var item in request.Edits)
        {
            if (!seen.Add(item.ProcedureId)) throw DuplicateTarget(item.ProcedureId);
            if (!byId.TryGetValue(item.ProcedureId, out var info))
                throw new RequestException("UnknownProcedure", $"Procedure {item.ProcedureId} does not belong to this session.");
            if (item.Name is null && item.Signature is null)
                throw new RequestException("InvalidBatch", $"Supply a name or signature for {item.ProcedureId}.");
            if (item.Name is { } name && name != info.Name)
            {
                ValidateIdentifier(name);
                names.Add((info.ProgramId, info.Address), name);
                edits.Add(new(AnalysisStage.Completed, "rename", info.ProgramId, info.Address, info.Id, Text: name));
            }
            if (item.Signature is { } signature && signature != info.Signature)
            {
                if (string.IsNullOrWhiteSpace(signature) || signature.Length > 4096)
                    throw new RequestException("InvalidSignature", "Provide a nonempty C function declaration of at most 4096 characters.");
                edits.Add(new(AnalysisStage.Completed, "signature", info.ProgramId, info.Address, info.Id, Text: signature));
            }
        }
        if (edits.Count == 0) return session.Info;
        CheckNames(session, names);
        var engine = EnsureAnalyzed(session);
        foreach (var edit in edits.Where(e => e.Kind == "signature"))
        {
            var program = FindProgram(session, engine, edit.ProgramId);
            if (new UserSignatureBuilder(program).ParseFunctionDeclaration(edit.Text!)?.Signature is null)
                throw new RequestException("InvalidSignature", $"Invalid C function signature for {edit.ProcedureId}.");
        }
        var kind = edits.Count > 1 ? "ProceduresEdited" :
            edits[0].Kind == "rename" ? "ProcedureRenamed" : "ProcedureSignatureChanged";
        return CommitCodeBatch(session, engine, edits, kind, request.ExpectedRevision, regenerate: true);
    });

    public Task<SessionInfo> SetDeclarationsAsync(SetDeclarationsRequest request) => OnEngine(() =>
    {
        ValidateBatch(request.Declarations);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var stage = session.Info.AnalysisStage;
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var procedures = session.Procedures.Where(p => p.ProgramId == request.ProgramId).ToDictionary(p => p.Address);
        var names = new Dictionary<(Guid, string), string>();
        var seen = new HashSet<ulong>();
        var edits = new List<StagedEdit>();
        foreach (var item in request.Declarations)
        {
            if (string.IsNullOrWhiteSpace(item.Text) || item.Text.Length > 4096)
                throw new RequestException("InvalidDeclaration", "Provide a declaration of at most 4096 characters.");
            var address = ParseMappedAddress(program, item.Address);
            if (!seen.Add(address.ToLinear())) throw DuplicateTarget(address);
            var parsed = UserDeclarations.Parse(program, address, item.Text);
            if (parsed.Kind == DeclarationKind.Invalid)
                throw new RequestException("InvalidDeclaration", $"Invalid declaration at {address}.");
            procedures.TryGetValue(address.ToString(), out var info);
            if (parsed.Kind is DeclarationKind.Signature or DeclarationKind.Name)
            {
                ValidateIdentifier(parsed.Name ?? "");
                if (!program.Procedures.ContainsKey(address) && stage >= AnalysisStage.Analyzed)
                    throw new RequestException("AnalysisCompleted", "Declare new procedures before data flow analysis, or restart the analysis first.");
                names.Add((request.ProgramId, address.ToString()), parsed.Name!);
            }
            edits.Add(new(stage, "declaration", request.ProgramId, address.ToString(), info?.Id, Text: parsed.Text));
        }
        CheckNames(session, names);
        return CommitCodeBatch(session, engine, edits, edits.Count == 1 ? "DeclarationChanged" : "DeclarationsChanged",
            request.ExpectedRevision, regenerate: stage == AnalysisStage.Completed && names.Count > 0);
    });

    private SessionInfo CommitCodeBatch(Session session, Decompiler engine, List<StagedEdit> edits, string kind,
        long expectedRevision, bool regenerate)
    {
        var signatures = new Dictionary<Guid, string>();
        void Apply()
        {
            foreach (var edit in edits)
            {
                var program = FindProgram(session, engine, edit.ProgramId);
                if (edit.Kind == "declaration")
                {
                    var parsed = ApplyDeclaration(program, engine, edit.Stage, ParseAddress(program, edit.Address!), edit.Text!);
                    if (parsed.Kind == DeclarationKind.Signature && edit.ProcedureId is { } id)
                        signatures[id] = parsed.Text;
                }
                else
                {
                    ApplyCodeEdit(session, program, engine, edit);
                    if (edit.Kind == "signature")
                        signatures[edit.ProcedureId!.Value] = edit.Text!;
                }
            }
        }

        // Completed programs cannot start another phase. Keep the engine work on
        // its serial queue, but let clients read the previous snapshot meanwhile.
        ProcedureInfo[]? procedures = null;
        var outputs = session.Outputs;
        if (regenerate)
        {
            try
            {
                Apply();
                engine.WriteDecompilerProducts();
                (procedures, outputs) = CaptureProducts(session, engine);
            }
            catch
            {
                lock (gate) DiscardEditedEngine(session);
                throw;
            }
        }
        lock (gate)
        {
            CheckRevision(session, expectedRevision);
            return CommitStagedEdits(session, edits, kind, () =>
            {
                if (!regenerate) Apply();
                foreach (var (id, signature) in signatures)
                    session.ProcedureSignatures[id] = signature;
                if (session.Info.AnalysisStage < AnalysisStage.Scanned) return;
                session.Outputs = outputs;
                session.Procedures = procedures ?? CaptureProcedures(session, engine);
                for (var i = 0; i < session.Procedures.Length; ++i)
                {
                    var info = session.Procedures[i];
                    if (signatures.TryGetValue(info.Id, out var signature))
                        session.Procedures[i] = info with { Signature = signature };
                }
            });
        }
    }

    public Task<SessionInfo> SetCommentsAsync(SetCommentsRequest request) => OnEngine(() =>
    {
        ValidateBatch(request.Comments);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var edits = new List<StagedEdit>();
        var seen = new HashSet<ulong>();
        foreach (var item in request.Comments)
        {
            if (item.Text?.Length > 4096)
                throw new RequestException("InvalidComment", "Use at most 4096 characters for a comment.");
            var address = ParseMappedAddress(program, item.Address);
            if (!seen.Add(address.ToLinear())) throw DuplicateTarget(address);
            var text = string.IsNullOrWhiteSpace(item.Text) ? null : item.Text.Trim();
            if (UserDeclarations.GetComment(program, address) != text)
                edits.Add(new(session.Info.AnalysisStage, "comment", request.ProgramId, address.ToString(), Text: text));
        }
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            if (edits.Count == 0) return session.Info;
            return CommitStagedEdits(session, edits, edits.Count == 1 ? "CommentChanged" : "CommentsChanged", () =>
            {
                foreach (var edit in edits)
                    ApplyCodeEdit(session, program, engine, edit);
            });
        }
    });
}
