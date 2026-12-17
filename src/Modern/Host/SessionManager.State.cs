using System.Text.Json;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private readonly Queue<StateChange> changes = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long sequence;
    public Guid InstanceId { get; } = Guid.NewGuid();

    public StateSnapshot GetState()
    {
        lock (gate)
            return new(InstanceId, sequence, sessions.Values.OrderBy(session => session.Info.Id).Select(session =>
                new SessionSnapshot(session.Info, session.Job is null ? null :
                    new JobStatus(session.Job.Id, session.Job.State, session.Job.Stage, session.Job.Error),
                    session.Info.AnalysisStage < AnalysisStage.Scanned ? 0 : session.Procedures.Length,
                    session.Outputs.Values.Select(output => output.Info).ToArray())).ToArray());
    }

    public async Task<ChangeBatch> GetChangesAsync(ChangeRequest request, CancellationToken cancellation)
    {
        ValidateRange(0, request.Count, 200);
        if (request.AfterSequence < 0 || request.WaitMilliseconds < 0 || request.WaitMilliseconds > 30000)
            throw new RequestException("InvalidRange", "Use a nonnegative sequence and a wait between 0 and 30000 milliseconds.");
        Task signal;
        lock (gate)
        {
            var batch = ReadChanges(request);
            if (batch.RequiresSnapshot || batch.Changes.Count > 0 || request.WaitMilliseconds == 0)
                return batch;
            signal = changed.Task;
        }
        try { await signal.WaitAsync(TimeSpan.FromMilliseconds(request.WaitMilliseconds), cancellation); }
        catch (TimeoutException) { }
        lock (gate)
            return ReadChanges(request);
    }

    private ChangeBatch ReadChanges(ChangeRequest request)
    {
        var resync = request.InstanceId != InstanceId || request.AfterSequence > sequence
            || (changes.TryPeek(out var oldest) && request.AfterSequence < oldest.Sequence - 1);
        var items = resync ? [] : changes.Where(change => change.Sequence > request.AfterSequence).Take(request.Count).ToArray();
        return new(InstanceId, items.Length > 0 ? items[^1].Sequence : sequence, items, resync);
    }

    private void Publish(Session session, string kind)
    {
        changes.Enqueue(new(++sequence, kind, session.Info.Id, session.Info.Revision));
        while (changes.Count > 1024)
            changes.Dequeue();
        var signal = changed;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
    }

    private void Commit(Session session, string kind, bool persist = true)
    {
        var previous = session.Info;
        session.Info = session.Info with { Revision = checked(session.Info.Revision + 1) };
        try
        {
            if (persist)
                Save(session);
        }
        catch
        {
            session.Info = previous;
            throw;
        }
        Publish(session, kind);
    }

    private static void CheckRevision(Session session, long? expected)
    {
        if (expected is { } revision && revision != session.Info.Revision)
            throw new RequestException("StaleRevision", $"Expected revision {revision}, but the session is at revision {session.Info.Revision}. Resynchronize before retrying.");
    }

    private sealed record StoredOutput(OutputInfo Info, string Text);
    private sealed record StoredSession(int Version, SessionInfo Info, OpenBinaryRequest Request,
        Dictionary<string, string> InputHashes, JobInfo? Job, ProcedureInfo[] Procedures, StoredOutput[] Outputs,
        AnalysisOptions? AnalysisOptions = null, Dictionary<Guid, string>? ProcedureSignatures = null,
        AnalysisStage? SavedAnalysisStage = null, ProjectInputEdit[]? ProjectEdits = null,
        Dictionary<Guid, ProgramPropertyEdit>? ProgramPropertyEdits = null, Dictionary<Guid, RegisterValue[]>? ProcedureAssumptions = null,
        StagedEdit[]? StagedEdits = null);

    private void Save(Session session)
    {
        var state = new StoredSession(1, session.Info, session.Request, session.InputHashes,
            session.Job is null ? null : Snapshot(session.Job), session.Procedures,
            session.Outputs.Values.Select(output => new StoredOutput(output.Info, output.Text)).ToArray(),
            session.AnalysisOptions, session.ProcedureSignatures, session.Info.AnalysisStage, session.ProjectEdits,
            session.ProgramPropertyEdits, session.ProcedureAssumptions, session.StagedEdits.ToArray());
        var directory = Path.Combine(outputDirectory, session.Info.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "session.json");
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, WireProtocol.Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private void Restore()
    {
        foreach (var directory in Directory.EnumerateDirectories(outputDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
                continue;
            var path = Path.Combine(directory, "session.json");
            if (!File.Exists(path))
                continue;
            StoredSession state;
            using (var stream = File.OpenRead(path))
                state = JsonSerializer.Deserialize<StoredSession>(stream, WireProtocol.Json)
                    ?? throw new InvalidDataException($"Null session manifest: {path}");
            if (state.Version != 1 || state.Info is null || state.Info.Id != id || state.Info.Revision < 1
                || state.Request is null || state.InputHashes is null || state.Procedures is null || state.Outputs is null
                || state.Info.Programs is null || state.Info.Programs.Count == 0)
                throw new InvalidDataException($"Invalid or unsupported session manifest: {path}");
            var analysisOptions = state.AnalysisOptions ?? state.Info.AnalysisOptions ?? new();
            var stage = state.SavedAnalysisStage
                ?? (state.Job?.State == JobState.Completed ? AnalysisStage.Completed : AnalysisStage.Initial);
            if (!Enum.IsDefined(stage))
                throw new InvalidDataException($"Invalid analysis stage in session manifest: {path}");
            var session = new Session(state.Info with { AnalysisOptions = analysisOptions, AnalysisStage = stage }, state.Request)
            {
                InputHashes = state.InputHashes,
                Procedures = state.Procedures,
                AnalysisOptions = analysisOptions,
                ProcedureSignatures = state.ProcedureSignatures ?? [],
                ProjectEdits = state.ProjectEdits ?? [],
                ProgramPropertyEdits = state.ProgramPropertyEdits ?? [],
                ProcedureAssumptions = state.ProcedureAssumptions ?? [],
                StagedEdits = state.StagedEdits?.ToList() ?? [],
                Outputs = state.Outputs.ToDictionary(output => output.Info.Id, output => (output.Info, output.Text))
            };
            if (state.Job is { } info)
            {
                var interrupted = info.State is JobState.Queued or JobState.Running;
                var job = new Job(info.Id, session)
                {
                    State = interrupted ? JobState.Failed : info.State,
                    Stage = interrupted ? "Interrupted" : info.Stage,
                    Error = interrupted ? "The host stopped before this job completed. Open the input again to retry." : info.Error,
                    RestoredDiagnostics = info.Diagnostics.ToArray(),
                    RestoredOutput = info.ConsoleOutput,
                    RestoredOmitted = info.OmittedDiagnostics
                };
                session.Job = job;
                jobs[job.Id] = job;
                if (interrupted)
                {
                    session.Info = session.Info with { Revision = checked(session.Info.Revision + 1) };
                    Save(session);
                }
            }
            RestoreLegacyProducts(session, directory);
            sessions[id] = session;
        }
    }
}
