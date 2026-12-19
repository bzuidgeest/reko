using System.Collections.Concurrent;
using System.ComponentModel.Design;
using System.Text;
using System.Threading.Channels;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Loading;
using Reko.Core.Services;
using Reko.Loading;
using Reko.Modern.Protocol;
using Reko.Services;

namespace Reko.Modern.Host;

public sealed class RequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed partial class SessionManager : IAsyncDisposable
{
    private sealed class Session(SessionInfo info, OpenBinaryRequest request)
    {
        public ServiceContainer? Services;
        public EngineListener Listener = new();
        public Decompiler? Engine;
        public bool Analyzed;
        public bool Scanned;
        public bool Flowed;
        public Dictionary<string, ScriptWatch> ScriptWatches = new(PathComparer);
        public Reko.Core.Serialization.SignatureSettings? LibrarySettings;
        public LibraryScan? LibraryScan;
        public ProjectInputEdit[] ProjectEdits = [];
        public Dictionary<Guid, ProgramPropertyEdit> ProgramPropertyEdits = [];
        public Dictionary<Guid, RegisterValue[]> ProcedureAssumptions = [];
        public List<StagedEdit> StagedEdits = [];
        public Dictionary<string, Guid>? RebuildProgramIds;
        public bool IsCandidate;
        public SessionInfo Info = info;
        public readonly OpenBinaryRequest Request = request;
        public AnalysisOptions AnalysisOptions = new();
        public Dictionary<string, string> InputHashes = [];
        public Dictionary<Guid, string> ProcedureSignatures = [];
        public Job? Job;
        public ProcedureInfo[] Procedures = [];
        public Dictionary<Guid, (OutputInfo Info, string Text)> Outputs = [];
        // Code view layouts of the current engine and revision; only the engine worker uses them.
        public Dictionary<string, CodeLayout> CodeLayouts = [];
        public CallIndex? CallIndex;
    }

    private sealed record ProjectInputEdit(ProjectInputKind Kind, string Path, bool Add);
    // A user edit replayed at the analysis stage at which it was made, so rebuilt engines match the original.
    private sealed record StagedEdit(AnalysisStage Stage, string Kind, Guid ProgramId, string? Address = null,
        Guid? ProcedureId = null, string? Text = null, string? EndAddress = null, bool Flag = false,
        RegisterValue[]? Values = null, ProcedureUserEdit? Procedure = null, string? Block = null, JumpTableDefinition? JumpTable = null);
    private sealed record ProcedureUserEdit(string Name, string? Signature, bool Decompile, bool Allocator, bool Terminates,
        bool IsAlloca, string? VarargsParser);
    private sealed record ProgramPropertyEdit(string Platform, string? OutputFilePolicy, string[] Heuristics,
        bool OnLoadScriptEnabled, string? OnLoadScript,
        IReadOnlyDictionary<string, string>? ProcessorOptions = null, IReadOnlyDictionary<string, string>? PlatformOptions = null,
        AssemblyOutputOptions? AssemblyOutput = null);

    private sealed class Job(Guid id, Session session, AnalysisStage target = AnalysisStage.Completed)
    {
        public readonly Guid Id = id;
        public readonly Session Session = session;
        public readonly AnalysisStage Target = target;
        public readonly CancellationTokenSource Cancellation = new();
        public JobState State = JobState.Queued;
        public string Stage = "Queued";
        public string? Error;
        public DiagnosticInfo[] RestoredDiagnostics = [];
        public int RestoredOmitted;
        public IReadOnlyDictionary<string, string>? RestoredOutput;
        public JobInfo? FrozenSnapshot;
    }

    private readonly EngineRuntime runtime;
    private readonly string outputDirectory;
    private readonly object gate = new();
    private readonly FileStream storeLease;
    private volatile bool stopping;
    private readonly ConcurrentDictionary<Guid, Session> sessions = new();
    private readonly ConcurrentDictionary<Guid, Job> jobs = new();
    private readonly Channel<Action> queue = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task worker;

    public SessionManager(EngineRuntime runtime, string outputDirectory)
    {
        this.runtime = runtime;
        this.outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(this.outputDirectory);
        storeLease = new FileStream(Path.Combine(this.outputDirectory, ".host.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Restore();
            worker = Task.Run(async () =>
            {
                await foreach (var action in queue.Reader.ReadAllAsync())
                    action();
            });
        }
        catch { storeLease.Dispose(); throw; }
    }
    public Task WorkerCompletion => worker;

    public SessionInfo[] ListSessions() { lock (gate) return sessions.Values.Select(session => session.Info).ToArray(); }
    public SessionInfo GetSession(Guid id) { lock (gate) return FindSession(id).Info; }

    public Task<SessionInfo> OpenAsync(string path)
        => OpenAsync(new OpenBinaryRequest(path));

    public async Task<SessionInfo> OpenAsync(OpenBinaryRequest request) =>
        (await OpenOrBrowseAsync(request)).Session
        ?? throw new RequestException("UnsupportedInput", "Select an archive member to open.");

    public Task<OpenResult> OpenOrBrowseAsync(OpenBinaryRequest request)
    {
        if (request.Fragments is { Length: > 16 } || request.Fragments?.Any(string.IsNullOrEmpty) == true)
            throw new RequestException("InvalidRequest", "Specify at most 16 nonempty archive fragments.");
        var path = request.Path;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new RequestException("InvalidPath", "Provide an absolute path to an existing binary.");
        if (request.Raw is not null && request.AssemblerArchitecture is not null)
            throw new RequestException("InvalidRequest", "Choose either raw-image options or an assembler, not both.");
        var completion = new TaskCompletionSource<OpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            ServiceContainer? services = null;
            try
            {
                // Resolve on the engine queue so simultaneous frontend opens see one project.
                if (request is { ReuseProject: true, ProjectPath: null, Raw: null, AssemblerArchitecture: null }
                    && request.Fragments is not { Length: > 0 })
                {
                    var existing = sessions.Values.FirstOrDefault(s => PathComparer.Equals(s.Info.ProjectPath, Path.GetFullPath(path)));
                    if (existing is not null)
                    {
                        completion.SetResult(new(existing.Info, null));
                        return;
                    }
                }
                var id = Guid.NewGuid();
                var session = new Session(new(id, Path.GetFullPath(path), [], null, AnalysisOptions: new(),
                    IsAssembled: request.AssemblerArchitecture is not null), request with { Path = Path.GetFullPath(path) });
                if (LoadEngine(session, null, out var entries) is null)
                {
                    completion.SetResult(new(null, entries));
                    return;
                }
                services = session.Services;
                lock (gate)
                {
                    if (stopping || worker.IsFaulted)
                        throw new RequestException("HostStopping", "The host is shutting down.");
                    if (session.Info.ProjectPath is null)
                    {
                        var projectPath = NewProjectPath(request);
                        session.Info = session.Info with { ProjectPath = projectPath };
                        ConfigureOutputs(session.Info, session.Engine!.Project, services!);
                        WriteAtomically(projectPath, SerializeProject(session, projectPath), overwrite: false);
                    }
                    Save(session);
                    sessions[id] = session;
                    WatchScripts(session);
                    Publish(session, "SessionOpened");
                    completion.SetResult(new(session.Info, null));
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Opening {path} failed: {exception}");
                services?.Dispose();
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    public JobInfo Start(Guid sessionId) => Start(sessionId, AnalysisStage.Completed);
    public JobInfo StartScan(Guid sessionId) => Start(sessionId, AnalysisStage.Scanned);

    // Runs the next Windows Forms phase: scanning, data flow analysis, or type reconstruction and structuring.
    public JobInfo StartNextPhase(Guid sessionId)
    {
        var stage = FindSession(sessionId).Info.AnalysisStage;
        if (stage == AnalysisStage.Completed)
            throw new RequestException("AlreadyStarted", "Decompilation has already finished. Restart the analysis to run it again.");
        return Start(sessionId, stage + 1);
    }

    private JobInfo Start(Guid sessionId, AnalysisStage target)
    {
        var session = FindSession(sessionId);
        lock (gate)
        {
            if (stopping || worker.IsFaulted)
                throw new RequestException("HostStopping", "The host is shutting down.");
            if (session.Info.ProjectPath is null || !File.Exists(session.Info.ProjectPath))
                throw new RequestException("NoProjectPath", "Save the project to a .dcproject file before starting analysis.");
            if (session.Job is { State: JobState.Queued or JobState.Running })
                throw new RequestException("AlreadyStarted", "An analysis job is already running for this session.");
            if (session.Job is { State: not JobState.Completed })
                throw new RequestException("AlreadyStarted", "The last analysis job did not complete. Restart the analysis to retry.");
            if (target <= session.Info.AnalysisStage)
                throw new RequestException("AlreadyStarted", $"The analysis has already reached the {session.Info.AnalysisStage} phase.");
            var oldJob = session.Job;
            if (oldJob is not null)
                oldJob.FrozenSnapshot = Snapshot(oldJob);
            var job = new Job(Guid.NewGuid(), session, target);
            var previous = session.Info;
            session.Job = job;
            session.Info = session.Info with { JobId = job.Id };
            jobs[job.Id] = job;
            try { Commit(session, "JobQueued"); Enqueue(() => Run(job)); }
            catch
            {
                session.Job = oldJob;
                session.Info = previous;
                jobs.TryRemove(job.Id, out _);
                job.Cancellation.Dispose();
                throw;
            }
            return Snapshot(job);
        }
    }

    public JobInfo GetJob(Guid id) => Snapshot(FindJob(id));
    public DiagnosticReport GetDiagnostics(DiagnosticsRequest request)
    {
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            var report = session.Job is { } job
                ? Snapshot(job).Report()
                : session.Listener.Snapshot(session.Procedures);
            return request.Filter is { } filter ? report with { Items = report.Items.Where(filter.Matches).ToArray() } : report;
        }
    }

    public SessionInfo SetAnalysisOptions(SetAnalysisOptionsRequest request)
    {
        if (request.Options is null)
            throw new RequestException("InvalidAnalysisOptions", "Analysis options must be provided.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            if (session.Job is not null)
                throw new RequestException("AnalysisStarted", "Analysis options cannot be changed after analysis has started.");
            var previousOptions = session.AnalysisOptions;
            session.AnalysisOptions = request.Options;
            session.Info = session.Info with { AnalysisOptions = request.Options };
            if (session.Engine is { } engine)
                foreach (var program in engine.Project.Programs)
                    program.User.ExtractResources = request.Options.ExtractResources;
            try { Commit(session, "AnalysisOptionsChanged"); }
            catch
            {
                session.AnalysisOptions = previousOptions;
                session.Info = session.Info with { AnalysisOptions = previousOptions };
                if (session.Engine is { } previousEngine)
                    foreach (var program in previousEngine.Project.Programs)
                        program.User.ExtractResources = previousOptions.ExtractResources;
                throw;
            }
            return session.Info;
        }
    }

    public JobInfo Cancel(Guid id)
    {
        var job = FindJob(id);
        lock (gate)
        {
            if ((job.State is JobState.Queued or JobState.Running) && !job.Cancellation.IsCancellationRequested)
            {
                job.Cancellation.Cancel();
                Commit(job.Session, "CancellationRequested");
            }
            return Snapshot(job);
        }
    }

    public ProcedurePage GetProcedures(ProcedureRequest request)
    {
        ValidateRange(request.Offset, request.Count, 200);
        if (request.Filter?.Length > 256)
            throw new RequestException("InvalidQuery", "The procedure filter must be at most 256 characters.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireScanned(session);
            if (!Enum.IsDefined(request.BaseFilter) || !Enum.IsDefined(request.SortBy))
                throw new RequestException("InvalidQuery", "Unknown procedure filter or sort order.");
            var filter = request.Filter;
            IEnumerable<ProcedureInfo> query = session.Procedures.Where(procedure =>
                (string.IsNullOrEmpty(filter)
                    || procedure.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || procedure.Address.Contains(filter, StringComparison.OrdinalIgnoreCase))
                && request.BaseFilter switch
                {
                    ProcedureFilter.Roots => procedure.IsRoot,
                    ProcedureFilter.Leaves => procedure.IsLeaf,
                    _ => true
                });
            // Procedures are captured in program and address order, which is the address sort.
            query = request.SortBy switch
            {
                ProcedureSort.Name => query.OrderBy(procedure => procedure.Name, StringComparer.OrdinalIgnoreCase),
                ProcedureSort.Segment => query.OrderBy(procedure => procedure.Segment ?? "", StringComparer.Ordinal),
                _ => query
            };
            if (request.Descending) query = query.Reverse();
            var procedures = query.ToArray();
            var total = procedures.Length;
            if (request.Offset > total)
                throw new RequestException("InvalidRange", "The offset exceeds the procedure count.");
            var items = procedures.Skip(request.Offset).Take(request.Count).ToArray();
            var next = request.Offset + items.Length;
            return new(items, total, next < total ? next : null, session.Info.Revision);
        }
    }

    public OutputInfo[] ListOutputs(Guid sessionId)
    {
        var session = FindSession(sessionId);
        lock (gate)
        {
            RequireCompleted(session);
            return session.Outputs.Values.Select(output => output.Info).ToArray();
        }
    }

    public OutputChunk GetOutput(OutputRequest request)
    {
        ValidateRange(request.Offset, request.Count, WireProtocol.MaximumChunkLength);
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireCompleted(session);
            if (!session.Outputs.TryGetValue(request.OutputId, out var output))
                throw new RequestException("UnknownOutput", "The output ID does not belong to this session.");
            return ReadText(output.Text, request.OutputId, request.Offset, request.Count, session.Info.Revision);
        }
    }

    private static OutputChunk ReadText(string text, Guid id, int offset, int count, long revision)
    {
        ValidateRange(offset, count, WireProtocol.MaximumChunkLength);
        if (offset > text.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the output length.");
        if (offset > 0 && offset < text.Length
            && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1]))
            throw new RequestException("InvalidRange", "The offset must not split a UTF-16 surrogate pair.");
        var length = Math.Min(count, text.Length - offset);
        var next = offset + length;
        if (length > 0 && next < text.Length
            && char.IsHighSurrogate(text[next - 1]) && char.IsLowSurrogate(text[next]))
        {
            if (length == 1)
                throw new RequestException("InvalidRange", "Count must be at least 2 to read this Unicode character.");
            --length;
            --next;
        }
        return new(id, text.Substring(offset, length), offset, next < text.Length ? next : null, revision);
    }

    private void Run(Job job)
    {
        var session = job.Session;
        try
        {
            var engine = EnsureEngine(session);
            session.Listener.Cancellation = job.Cancellation.Token;
            lock (gate) { job.State = JobState.Running; Commit(session, "JobRunning", persist: false); }
            var operations = new List<(string, Action)>();
            if (!session.Scanned)
            {
                operations.Add(("Extracting resources", engine.ExtractResources));
                operations.Add(("Scanning", () => ScanWithLibraries(session, engine)));
                operations.Add(("Applying scan edits", () =>
                    ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Scanned)));
            }
            if (job.Target >= AnalysisStage.Analyzed && !session.Flowed)
            {
                operations.Add(("Analyzing data flow", engine.AnalyzeDataFlow));
                operations.Add(("Applying data flow edits", () =>
                    ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Analyzed)));
            }
            if (job.Target == AnalysisStage.Completed)
            {
                operations.Add(("Reconstructing types", engine.ReconstructTypes));
                operations.Add(("Structuring code", engine.StructureProgram));
                operations.Add(("Writing output", engine.WriteDecompilerProducts));
            }
            foreach (var (name, operation) in operations)
            {
                job.Cancellation.Token.ThrowIfCancellationRequested();
                lock (gate) { job.Stage = name; Commit(session, "JobProgress", persist: false); }
                operation();
                job.Cancellation.Token.ThrowIfCancellationRequested();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", $"The engine reported errors during {name}.");
            }
            job.Cancellation.Token.ThrowIfCancellationRequested();
            var (procedures, outputs) = job.Target != AnalysisStage.Completed
                ? (CaptureProcedures(session, engine), new Dictionary<Guid, (OutputInfo Info, string Text)>())
                : CaptureProducts(session, engine);
            job.Cancellation.Token.ThrowIfCancellationRequested();
            lock (gate)
            {
                var previousProcedures = session.Procedures;
                var previousOutputs = session.Outputs;
                var previousInfo = session.Info;
                var previousFlags = (session.Scanned, session.Flowed, session.Analyzed);
                session.Scanned = true;
                session.Flowed = job.Target >= AnalysisStage.Analyzed;
                session.Analyzed = job.Target == AnalysisStage.Completed;
                session.Procedures = procedures;
                session.Outputs = outputs;
                session.Info = session.Info with { AnalysisStage = job.Target };
                job.State = JobState.Completed;
                job.Stage = job.Target.ToString();
                try { Commit(session, "JobCompleted"); }
                catch
                {
                    session.Procedures = previousProcedures;
                    session.Outputs = previousOutputs;
                    session.Info = previousInfo;
                    (session.Scanned, session.Flowed, session.Analyzed) = previousFlags;
                    job.State = JobState.Running;
                    job.Stage = "Persistence failed";
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            lock (gate) { job.State = JobState.Cancelled; job.Stage = "Cancelled"; Commit(session, "JobCancelled"); }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Analysis job {job.Id} failed: {exception}");
            session.Listener.Error(exception, "Analysis failed");
            lock (gate)
            {
                job.State = JobState.Failed;
                job.Stage = "Failed";
                job.Error = exception.Message;
                Commit(session, "JobFailed");
            }
        }
    }

    private Session FindSession(Guid id) => sessions.TryGetValue(id, out var session)
        ? session : throw new RequestException("UnknownSession", "The session ID is not known to this host.");
    private Job FindJob(Guid id) => jobs.TryGetValue(id, out var job)
        ? job : throw new RequestException("UnknownJob", "The job ID is not known to this host.");
    private static void RequireCompleted(Session session)
    {
        if (session.Job?.State != JobState.Completed || session.Info.AnalysisStage != AnalysisStage.Completed)
            throw new RequestException("NotReady", "Analysis must complete successfully before reading results.");
    }
    private static void RequireScanned(Session session)
    {
        if (session.Info.AnalysisStage < AnalysisStage.Scanned)
            throw new RequestException("NotReady", "Scanning must complete successfully before reading procedures.");
    }
    private static void ValidateRange(int offset, int count, int maximum)
    {
        if (offset < 0 || count < 1 || count > maximum)
            throw new RequestException("InvalidRange", $"Offset must be nonnegative and count must be between 1 and {maximum}.");
    }
    private JobInfo Snapshot(Job job)
    {
        lock (gate)
        {
            if (job.FrozenSnapshot is { } frozen)
                return frozen;
            var diagnostics = job.Session.Listener.Snapshot(job.Session.Procedures);
            var output = job.RestoredOutput?.ToDictionary() ?? new Dictionary<string, string>();
            foreach (var (source, text) in diagnostics.ConsoleOutput)
            {
                var merged = output.GetValueOrDefault(source) + text;
                output[source] = merged.Length > 65536 ? merged[^65536..] : merged;
            }
            var items = job.RestoredDiagnostics.Concat(diagnostics.Items).ToArray();
            return new(job.Id, job.Session.Info.Id, job.State, job.Stage, job.Error,
                items.Take(256).ToArray(), job.RestoredOmitted + diagnostics.Omitted + Math.Max(0, items.Length - 256), output);
        }
    }
    private void Enqueue(Action action)
    {
        if (stopping || worker.IsFaulted || !queue.Writer.TryWrite(action))
            throw new RequestException("HostStopping", "The host is shutting down.");
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            stopping = true;
            foreach (var job in jobs.Values) job.Cancellation.Cancel();
            queue.Writer.TryComplete();
        }
        try { await worker; }
        finally
        {
            try
            {
                foreach (var session in sessions.Values)
                {
                    StopWatchingScripts(session);
                    session.Services?.Dispose();
                }
                foreach (var job in jobs.Values) job.Cancellation.Dispose();
            }
            finally { storeLease.Dispose(); }
        }
    }

    private sealed class DiagnosticOutputService(EngineListener listener) : IOutputService
    {
        public TextWriter EnsureOutputSource(string sourceName) => new DiagnosticWriter(listener, sourceName);
    }
    private sealed class SessionPluginLoader(EngineRuntime runtime) : IPluginLoaderService
    {
        public Type GetType(string fullyQualifiedName) => runtime.GetType(fullyQualifiedName);
    }
    private sealed class DiagnosticWriter(EngineListener listener, string source) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => listener.WriteOutput(source, value.ToString());
        public override void Write(string? value)
        {
            if (value is not null) listener.WriteOutput(source, value);
        }
    }
}
