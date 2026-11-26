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
        public SessionInfo Info = info;
        public readonly OpenBinaryRequest Request = request;
        public Dictionary<string, string> InputHashes = [];
        public Job? Job;
        public ProcedureInfo[] Procedures = [];
        public Dictionary<Guid, (OutputInfo Info, string Text)> Outputs = [];
    }

    private sealed class Job(Guid id, Session session)
    {
        public readonly Guid Id = id;
        public readonly Session Session = session;
        public readonly CancellationTokenSource Cancellation = new();
        public JobState State = JobState.Queued;
        public string Stage = "Queued";
        public string? Error;
        public DiagnosticInfo[] RestoredDiagnostics = [];
        public int RestoredOmitted;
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

    public Task<SessionInfo> OpenAsync(OpenBinaryRequest request)
    {
        var path = request.Path;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new RequestException("InvalidPath", "Provide an absolute path to an existing binary.");
        var completion = new TaskCompletionSource<SessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            ServiceContainer? services = null;
            try
            {
                var id = Guid.NewGuid();
                var session = new Session(new(id, Path.GetFullPath(path), [], null), request);
                EnsureEngine(session);
                services = session.Services;
                lock (gate)
                {
                    if (stopping || worker.IsFaulted)
                        throw new RequestException("HostStopping", "The host is shutting down.");
                    Save(session);
                    sessions[id] = session;
                    Publish(session, "SessionOpened");
                    completion.SetResult(session.Info);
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

    public JobInfo Start(Guid sessionId)
    {
        var session = FindSession(sessionId);
        lock (gate)
        {
            if (stopping || worker.IsFaulted)
                throw new RequestException("HostStopping", "The host is shutting down.");
            if (session.Job is not null)
                throw new RequestException("AlreadyStarted", "This session already has an analysis job. Open a new session to retry.");
            var job = new Job(Guid.NewGuid(), session);
            var previous = session.Info;
            session.Job = job;
            session.Info = session.Info with { JobId = job.Id };
            jobs[job.Id] = job;
            try { Commit(session, "JobQueued"); Enqueue(() => Run(job)); }
            catch
            {
                session.Job = null;
                session.Info = previous;
                jobs.TryRemove(job.Id, out _);
                job.Cancellation.Dispose();
                throw;
            }
            return Snapshot(job);
        }
    }

    public JobInfo GetJob(Guid id) => Snapshot(FindJob(id));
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
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireCompleted(session);
            var total = session.Procedures.Length;
            if (request.Offset > total)
                throw new RequestException("InvalidRange", "The offset exceeds the procedure count.");
            var items = session.Procedures.Skip(request.Offset).Take(request.Count).ToArray();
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
            foreach (var (name, operation) in new (string, Action)[]
            {
                ("Scanning", engine.ScanPrograms),
                ("Analyzing data flow", engine.AnalyzeDataFlow),
                ("Reconstructing types", engine.ReconstructTypes),
                ("Structuring code", engine.StructureProgram),
                ("Writing output", engine.WriteDecompilerProducts)
            })
            {
                job.Cancellation.Token.ThrowIfCancellationRequested();
                lock (gate) { job.Stage = name; Commit(session, "JobProgress", persist: false); }
                operation();
                job.Cancellation.Token.ThrowIfCancellationRequested();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", $"The engine reported errors during {name}.");
            }
            job.Cancellation.Token.ThrowIfCancellationRequested();
            var (procedures, outputs) = CaptureProducts(session, engine);
            job.Cancellation.Token.ThrowIfCancellationRequested();
            lock (gate)
            {
                var previousProcedures = session.Procedures;
                var previousOutputs = session.Outputs;
                session.Analyzed = true;
                session.Procedures = procedures;
                session.Outputs = outputs;
                job.State = JobState.Completed;
                job.Stage = "Completed";
                try { Commit(session, "JobCompleted"); }
                catch
                {
                    session.Procedures = previousProcedures;
                    session.Outputs = previousOutputs;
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
        if (session.Job?.State != JobState.Completed)
            throw new RequestException("NotReady", "Analysis must complete successfully before reading results.");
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
            var diagnostics = job.Session.Listener.Snapshot();
            var items = job.RestoredDiagnostics.Concat(diagnostics.Items).ToArray();
            return new(job.Id, job.Session.Info.Id, job.State, job.Stage, job.Error,
                items.Take(256).ToArray(), job.RestoredOmitted + diagnostics.Omitted + Math.Max(0, items.Length - 256));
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
                foreach (var session in sessions.Values) session.Services?.Dispose();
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
        private readonly StringBuilder line = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value)
        {
            if (value == '\n')
                Flush();
            else if (value != '\r')
            {
                line.Append(value);
                if (line.Length >= 2048)
                    Flush();
            }
        }
        public override void Flush()
        {
            if (line.Length == 0)
                return;
            listener.Info($"{source}: {line}");
            line.Clear();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Flush();
            base.Dispose(disposing);
        }
    }
}
