using Reko.Core;
using Reko.Core.Graphs;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    // One active program per session. Keep IDs and addresses, never references to an old engine.
    private sealed class CallIndex
    {
        public Guid ProgramId { get; }
        public long Revision { get; }
        public Dictionary<Guid, ProcedureInfo> ById { get; }
        private readonly Dictionary<string, CallTarget> byAddress;
        private ILookup<string, CallTarget>? externalCallers;

        public CallIndex(Session session, Guid programId, long revision)
        {
            ProgramId = programId;
            Revision = revision;
            ById = session.Procedures.Where(p => p.ProgramId == programId).ToDictionary(p => p.Id);
            byAddress = ById.Values.ToDictionary(p => p.Address, p => new CallTarget(p.Id, p.Name, p.Address));
        }

        public CallTarget? Target(ProcedureBase callable) => callable is Procedure proc
            ? byAddress.GetValueOrDefault(proc.EntryAddress.ToString())
            : new(null, callable.Name, null);

        // Group separate loader objects for the same import. Only the first external
        // lookup needs to walk all statements, even when callers span many pages.
        public IEnumerable<CallTarget> ExternalCallers(Reko.Core.Program program, string name)
        {
            externalCallers ??= (from proc in program.Procedures.Values
                                 let caller = Target(proc)
                                 where caller is not null
                                 from callee in CallGraph.ReferencedProcedures(proc)
                                 where callee is not Procedure
                                 select (callee.Name, caller)).ToLookup(pair => pair.Name, pair => pair.caller!);
            return externalCallers[name];
        }
    }

    public Task<CallHierarchyPage> GetCallHierarchyAsync(CallHierarchyRequest request) => OnEngine(() =>
    {
        ValidateRange(request.CallerOffset, request.Count, 200);
        ValidateRange(request.CalleeOffset, request.Count, 200);
        if (request.ProcedureId.HasValue == (request.ExternalName is not null) || request.ExternalName is "")
            throw new RequestException("InvalidRequest", "Choose one procedure ID or external name.");

        var session = FindSession(request.SessionId);
        long revision;
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            revision = session.Info.Revision;
        }
        RequireScanned(session);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var index = session.CallIndex;
        if (index is null || index.ProgramId != request.ProgramId || index.Revision != revision)
            session.CallIndex = index = new CallIndex(session, request.ProgramId, revision);

        CallNeighbors Page(IEnumerable<CallTarget?> neighbors, int offset)
        {
            var ordered = neighbors.OfType<CallTarget>().Distinct()
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Address, StringComparer.Ordinal).ToArray();
            if (offset > ordered.Length)
                throw new RequestException("InvalidRange", "The offset exceeds the number of related procedures.");
            var items = ordered.Skip(offset).Take(request.Count).ToArray();
            int next = offset + items.Length;
            return new(items, ordered.Length, next < ordered.Length ? next : null);
        }

        if (request.ProcedureId is { } id)
        {
            if (!index.ById.TryGetValue(id, out var info)
                || !program.Procedures.TryGetValue(ParseAddress(program, info.Address), out var procedure))
                throw new RequestException("UnknownProcedure", "The procedure does not belong to this program.");
            var callers = program.CallGraph.CallerProcedures(procedure);
            var callees = CallGraph.ReferencedProcedures(procedure).Concat(program.CallGraph.Callees(procedure));
            return new CallHierarchyPage(new(id, info.Name, info.Address),
                Page(callers.Select(index.Target), request.CallerOffset),
                Page(callees.Select(index.Target), request.CalleeOffset), revision, info.Signature);
        }

        var external = request.ExternalName!;
        var incoming = Page(index.ExternalCallers(program, external), request.CallerOffset);
        if (incoming.Total == 0)
            throw new RequestException("UnknownProcedure", "This program does not reference that external name.");
        return new CallHierarchyPage(new(null, external, null), incoming, Page([], request.CalleeOffset), revision);
    });
}
