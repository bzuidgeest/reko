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

public sealed class SessionManager : IAsyncDisposable
{
    private sealed class Session(Guid id, string path, ServiceContainer services, EngineListener listener, Decompiler engine)
    {
        public readonly object Gate = new();
        public readonly ServiceContainer Services = services;
        public readonly EngineListener Listener = listener;
        public readonly Decompiler Engine = engine;
        public SessionInfo Info = new(id, path, engine.Project.Programs.Select(
            program => new ProgramInfo(Guid.NewGuid(), program.Name, program.Architecture.Name)).ToArray(), null);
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
    }

    private readonly EngineRuntime runtime;
    private readonly string outputDirectory;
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
        worker = Task.Run(async () =>
        {
            await foreach (var action in queue.Reader.ReadAllAsync())
                action();
        });
    }

    public SessionInfo[] ListSessions() => sessions.Values.Select(Snapshot).ToArray();
    public SessionInfo GetSession(Guid id) => Snapshot(FindSession(id));
    private static SessionInfo Snapshot(Session session) { lock (session.Gate) return session.Info; }

    public Task<SessionInfo> OpenAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new RequestException("InvalidPath", "Provide an absolute path to an existing binary.");
        var completion = new TaskCompletionSource<SessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            var services = new ServiceContainer();
            try
            {
                var listener = new EngineListener();
                var fileSystem = new FileSystemService();
                var decompilerService = new DecompilerService();
                services.AddService<IDecompilerService>(decompilerService);
                services.AddService<IPluginLoaderService>(new SessionPluginLoader(runtime));
                services.AddService<IFileSystemService>(fileSystem);
                services.AddService<IEventListener>(listener);
                services.AddService<IDecompilerEventListener>(listener);
                var configuration = RekoConfigurationService.Load(services, Path.Combine(runtime.DirectoryPath, "reko.config"));
                services.AddService<IConfigurationService>(configuration);
                services.AddService<ITypeLibraryLoaderService>(new TypeLibraryLoaderServiceImpl(services));
                services.AddService<IDecompiledFileService>(new DecompiledFileService(services, fileSystem, listener));
                services.AddService<ITestGenerationService>(new TestGenerationService(services));
                services.AddService<IOutputService>(new DiagnosticOutputService(listener));
                var input = new Loader(services).Load(ImageLocation.FromUri(path));
                if (input is not Reko.Core.Program program)
                    throw new RequestException("UnsupportedInput", "Phase 1 supports recognized binary files, not Reko projects or raw images.");
                if (listener.HasErrors)
                    throw new RequestException("LoadFailed", "The loader reported errors. See host diagnostics.");
                var id = Guid.NewGuid();
                var directory = Path.Combine(outputDirectory, id.ToString("N"));
                Directory.CreateDirectory(directory);
                program.SourceDirectory = directory;
                program.IncludeDirectory = directory;
                program.DisassemblyDirectory = directory;
                program.ResourcesDirectory = Path.Combine(directory, "resources");
                program.User.ExtractResources = false;
                var engine = new Decompiler(Project.FromSingleProgram(program), services);
                decompilerService.Decompiler = engine;
                var session = new Session(id, Path.GetFullPath(path), services, listener, engine);
                sessions[id] = session;
                completion.SetResult(session.Info);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Opening {path} failed: {exception}");
                services.Dispose();
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    public JobInfo Start(Guid sessionId)
    {
        var session = FindSession(sessionId);
        lock (session.Gate)
        {
            if (session.Job is not null)
                throw new RequestException("AlreadyStarted", "This session already has an analysis job. Open a new session to retry.");
            var job = new Job(Guid.NewGuid(), session);
            session.Job = job;
            session.Info = session.Info with { JobId = job.Id };
            jobs[job.Id] = job;
            Enqueue(() => Run(job));
            return Snapshot(job);
        }
    }

    public JobInfo GetJob(Guid id) => Snapshot(FindJob(id));
    public JobInfo Cancel(Guid id)
    {
        var job = FindJob(id);
        lock (job.Session.Gate)
        {
            if (job.State is JobState.Queued or JobState.Running)
                job.Cancellation.Cancel();
            return Snapshot(job);
        }
    }

    public ProcedurePage GetProcedures(ProcedureRequest request)
    {
        ValidateRange(request.Offset, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (session.Gate)
        {
            RequireCompleted(session);
            var total = session.Procedures.Length;
            if (request.Offset > total)
                throw new RequestException("InvalidRange", "The offset exceeds the procedure count.");
            var items = session.Procedures.Skip(request.Offset).Take(request.Count).ToArray();
            var next = request.Offset + items.Length;
            return new(items, total, next < total ? next : null);
        }
    }

    public OutputInfo[] ListOutputs(Guid sessionId)
    {
        var session = FindSession(sessionId);
        lock (session.Gate)
        {
            RequireCompleted(session);
            return session.Outputs.Values.Select(output => output.Info).ToArray();
        }
    }

    public OutputChunk GetOutput(OutputRequest request)
    {
        ValidateRange(request.Offset, request.Count, WireProtocol.MaximumChunkLength);
        var session = FindSession(request.SessionId);
        lock (session.Gate)
        {
            RequireCompleted(session);
            if (!session.Outputs.TryGetValue(request.OutputId, out var output))
                throw new RequestException("UnknownOutput", "The output ID does not belong to this session.");
            if (request.Offset > output.Text.Length)
                throw new RequestException("InvalidRange", "The offset exceeds the output length.");
            if (request.Offset > 0 && request.Offset < output.Text.Length
                && char.IsLowSurrogate(output.Text[request.Offset]) && char.IsHighSurrogate(output.Text[request.Offset - 1]))
                throw new RequestException("InvalidRange", "The offset must not split a UTF-16 surrogate pair.");
            var length = Math.Min(request.Count, output.Text.Length - request.Offset);
            var next = request.Offset + length;
            if (length > 0 && next < output.Text.Length
                && char.IsHighSurrogate(output.Text[next - 1]) && char.IsLowSurrogate(output.Text[next]))
            {
                if (length == 1)
                    throw new RequestException("InvalidRange", "Count must be at least 2 to read this Unicode character.");
                --length;
                --next;
            }
            return new(request.OutputId, output.Text.Substring(request.Offset, length), request.Offset,
                next < output.Text.Length ? next : null);
        }
    }

    private void Run(Job job)
    {
        var session = job.Session;
        try
        {
            session.Listener.Cancellation = job.Cancellation.Token;
            session.Listener.StageChanged = stage => { lock (session.Gate) job.Stage = stage; };
            lock (session.Gate) job.State = JobState.Running;
            foreach (var (name, operation) in new (string, Action)[]
            {
                ("Scanning", session.Engine.ScanPrograms),
                ("Analyzing data flow", session.Engine.AnalyzeDataFlow),
                ("Reconstructing types", session.Engine.ReconstructTypes),
                ("Structuring code", session.Engine.StructureProgram),
                ("Writing output", session.Engine.WriteDecompilerProducts)
            })
            {
                job.Cancellation.Token.ThrowIfCancellationRequested();
                lock (session.Gate) job.Stage = name;
                operation();
                job.Cancellation.Token.ThrowIfCancellationRequested();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", $"The engine reported errors during {name}.");
            }
            job.Cancellation.Token.ThrowIfCancellationRequested();
            var procedures = session.Engine.Project.Programs.SelectMany((program, index) =>
                program.Procedures.Select(procedure =>
                    new ProcedureInfo(Guid.NewGuid(), session.Info.Programs[index].Id, procedure.Value.Name, procedure.Key.ToString()))).ToArray();
            var outputs = new Dictionary<Guid, (OutputInfo, string)>();
            long totalBytes = 0;
            foreach (var file in Directory.EnumerateFiles(session.Engine.Project.Programs[0].SourceDirectory).Order())
            {
                if (Path.GetExtension(file) is not (".c" or ".h" or ".asm" or ".dis"))
                    continue;
                var size = new FileInfo(file).Length;
                totalBytes += size;
                if (size > 16 * 1024 * 1024 || totalBytes > 64 * 1024 * 1024)
                    throw new RequestException("OutputTooLarge", "Phase 1 supports at most 16 MiB per output and 64 MiB per session.");
                var text = File.ReadAllText(file);
                var id = Guid.NewGuid();
                outputs[id] = (new OutputInfo(id, Path.GetFileName(file), text.Length), text);
            }
            if (!outputs.Values.Any(output => output.Item1.Name.EndsWith(".c", StringComparison.Ordinal)))
                throw new RequestException("NoOutput", "The engine produced no decompiled C output.");
            job.Cancellation.Token.ThrowIfCancellationRequested();
            lock (session.Gate)
            {
                session.Procedures = procedures;
                session.Outputs = outputs;
                job.State = JobState.Completed;
                job.Stage = "Completed";
            }
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            lock (session.Gate) { job.State = JobState.Cancelled; job.Stage = "Cancelled"; }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Analysis job {job.Id} failed: {exception}");
            session.Listener.Error(exception, "Analysis failed");
            lock (session.Gate)
            {
                job.State = JobState.Failed;
                job.Stage = "Failed";
                job.Error = exception.Message;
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
    private static JobInfo Snapshot(Job job)
    {
        lock (job.Session.Gate)
        {
            var diagnostics = job.Session.Listener.Snapshot();
            return new(job.Id, job.Session.Info.Id, job.State, job.Stage, job.Error, diagnostics.Items, diagnostics.Omitted);
        }
    }
    private void Enqueue(Action action)
    {
        if (!queue.Writer.TryWrite(action))
            throw new RequestException("HostStopping", "The host is shutting down.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var job in jobs.Values)
            job.Cancellation.Cancel();
        queue.Writer.TryComplete();
        await worker;
        foreach (var session in sessions.Values)
            session.Services.Dispose();
        foreach (var job in jobs.Values)
            job.Cancellation.Dispose();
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
