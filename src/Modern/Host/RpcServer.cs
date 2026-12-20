using System.Reflection;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetMQ;
using NetMQ.Sockets;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed class RpcServer
{
    private sealed record Reply(byte[] Identity, RpcResponse Response, bool Shutdown);
    private readonly bool shared;
    public string Endpoint { get; private set; }
    private readonly byte[] tokenHash;
    private readonly SessionManager sessions;
    private readonly EngineRuntime runtime;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RpcServer(ConnectionOptions connection, SessionManager sessions, EngineRuntime runtime, bool shared = false)
    {
        connection.Validate();
        Endpoint = connection.Endpoint;
        this.shared = shared;
        tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(connection.AccessToken));
        this.sessions = sessions;
        this.runtime = runtime;
    }

    public Task Ready => ready.Task;
    public Task RunAsync(CancellationToken cancellation) => Task.Factory.StartNew(
        () => Run(cancellation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Run(CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var monitor = new CancellationTokenSource();
        var workerFault = sessions.WorkerCompletion.ContinueWith(_ => stop.Cancel(),
            monitor.Token, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var pending = new ConcurrentDictionary<Task, byte>();
        using var socket = new RouterSocket();
        using var replies = new NetMQQueue<Reply>();
        using var poller = new NetMQPoller { socket, replies };
        socket.Options.Linger = TimeSpan.Zero;
        socket.Options.MaxMsgSize = 1024 * 1024;
        try
        {
            if (shared)
                Endpoint = $"tcp://127.0.0.1:{socket.BindRandomPort("tcp://127.0.0.1")}";
            else
                socket.Bind(Endpoint);
            replies.ReceiveReady += (_, _) =>
            {
                var reply = replies.Dequeue()
                    ?? throw new InvalidOperationException("The response queue signalled readiness without a response.");
                var message = new NetMQMessage();
                message.Append(reply.Identity);
                message.Append(JsonSerializer.Serialize(reply.Response, WireProtocol.Json));
                if (!socket.TrySendMultipartMessage(TimeSpan.FromMilliseconds(100), message))
                    Console.Error.WriteLine($"Could not deliver response {reply.Response.RequestId}; the client may have disconnected.");
                if (reply.Shutdown)
                {
                    socket.Options.Linger = TimeSpan.FromSeconds(1);
                    stop.Cancel();
                }
            };
            socket.ReceiveReady += (_, _) =>
            {
                var message = socket.ReceiveMultipartMessage();
                if (message.FrameCount != 2)
                {
                    Console.Error.WriteLine("Rejected a request with an invalid frame count.");
                    return;
                }
                var task = HandleAsync(message[0].ToByteArray(), message[1].ConvertToString(), replies, stop.Token);
                pending[task] = 0;
                _ = task.ContinueWith(completed => pending.TryRemove(completed, out _),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            };
            using var registration = stop.Token.Register(poller.StopAsync);
            ready.TrySetResult();
            if (!stop.IsCancellationRequested)
                poller.Run();
            Task.WhenAll(pending.Keys).GetAwaiter().GetResult();
            if (sessions.WorkerCompletion.IsFaulted)
                sessions.WorkerCompletion.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            ready.TrySetException(exception);
            throw;
        }
        finally
        {
            monitor.Cancel();
            try { workerFault.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (monitor.IsCancellationRequested) { }
        }
    }

    private async Task HandleAsync(byte[] identity, string json, NetMQQueue<Reply> replies, CancellationToken cancellation)
    {
        var requestId = Guid.Empty;
        RpcResponse response;
        bool shutdown = false;
        try
        {
            var request = JsonSerializer.Deserialize<RpcRequest>(json, WireProtocol.Json)
                ?? throw new RequestException("InvalidRequest", "The request must be an object.");
            requestId = request.RequestId;
            bool challenge = shared && request.Method == "host.probe";
            if (!challenge && (request.AccessToken is null || request.AccessToken.Length > 128
                || !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(request.AccessToken)), tokenHash)))
                throw new RequestException("Unauthorized", "The host access token is invalid.");
            if (request.Version != WireProtocol.Version)
                throw new RequestException("UnsupportedVersion", $"This host supports protocol version {WireProtocol.Version}.");
            if (requestId == Guid.Empty)
                throw new RequestException("InvalidRequest", "A nonempty request ID is required.");
            object result = request.Method switch
            {
                "host.probe" when challenge => HostProof.Sign(tokenHash, Read<HostChallenge>(request).Nonce,
                    sessions.InstanceId, Environment.ProcessId),
                "host.shutdown" when shared => Read<HostShutdown>(request).InstanceId == sessions.InstanceId
                    ? true : throw new RequestException("WrongInstance", "The host instance changed."),
                "host.info" => new HostInfo(WireProtocol.Version, runtime.DirectoryPath, sessions.InstanceId, EngineVersion),
                "sessions.open-or-browse" or "sessions.create-or-browse" => await sessions.OpenOrBrowseAsync(Read<OpenBinaryRequest>(request)).WaitAsync(cancellation),
                "host.symbol-sources" => await sessions.GetSymbolSourcesAsync().WaitAsync(cancellation),
                "host.symbol-classes" => await sessions.GetSymbolClassesAsync(Read<SymbolAssembly>(request)).WaitAsync(cancellation),
                "types.check" => await sessions.CheckTypeAsync(Read<TypeCheckRequest>(request)).WaitAsync(cancellation),
                "types.preview" => await sessions.PreviewStructureAsync(Read<StructureDraft>(request)).WaitAsync(cancellation),
                "host.formats" => await sessions.GetFormatsAsync().WaitAsync(cancellation),
                "state.snapshot" => sessions.GetState(),
                "state.changes" => await sessions.GetChangesAsync(Read<ChangeRequest>(request), cancellation),
                "sessions.list" => sessions.ListSessions(),
                "sessions.open" or "sessions.create" => await sessions.OpenAsync(Read<OpenBinaryRequest>(request)).WaitAsync(cancellation),
                "sessions.get" => sessions.GetSession(Read<SessionRequest>(request).SessionId),
                "host.signature-directory" => sessions.GetSignatureDirectory(),
                "host.set-signature-directory" => await sessions.SetSignatureDirectoryAsync(Read<SignatureDirectoryEdit>(request)).WaitAsync(cancellation),
                "sessions.libraries" => await sessions.GetLibrariesAsync(Read<SessionRequest>(request)).WaitAsync(cancellation),
                "sessions.edit-library" => await sessions.EditLibraryAsync(Read<LibraryEditRequest>(request)).WaitAsync(cancellation),
                "sessions.project-details" => await sessions.GetProjectDetailsAsync(Read<SessionRequest>(request)).WaitAsync(cancellation),
                "sessions.edit-input" => await sessions.EditProjectInputAsync(Read<ProjectInputRequest>(request)).WaitAsync(cancellation),
                "sessions.analysis-options" => sessions.SetAnalysisOptions(Read<SetAnalysisOptionsRequest>(request)),
                "sessions.save-project" => await sessions.SaveProjectAsync(Read<SaveProjectRequest>(request)).WaitAsync(cancellation),
                "sessions.close" => await sessions.CloseSessionAsync(Read<CloseSessionRequest>(request)).WaitAsync(cancellation),
                "sessions.new-script" => await sessions.CreateScriptAsync(Read<NewScriptRequest>(request)).WaitAsync(cancellation),
                "sessions.read-file" => await sessions.ReadProjectFileAsync(Read<ProjectFileRequest>(request)).WaitAsync(cancellation),
                "sessions.write-script" => await sessions.WriteScriptAsync(Read<WriteScriptRequest>(request)).WaitAsync(cancellation),
                "host.assemblers" => await sessions.GetAssemblersAsync().WaitAsync(cancellation),
                "programs.properties" => await sessions.GetProgramPropertiesAsync(Read<ProgramPropertiesRequest>(request)).WaitAsync(cancellation),
                "programs.set-on-load-script" => await sessions.SetOnLoadScriptAsync(Read<SetOnLoadScriptRequest>(request)).WaitAsync(cancellation),
                "programs.set-properties" => await sessions.SetProgramPropertiesAsync(Read<SetProgramPropertiesRequest>(request)).WaitAsync(cancellation),
                "programs.segments" => await sessions.GetSegmentsAsync(Read<ProgramRequest>(request)).WaitAsync(cancellation),
                "programs.segment-procedures" => await sessions.GetSegmentProceduresAsync(Read<SegmentProcedureRequest>(request)).WaitAsync(cancellation),
                "programs.globals" => await sessions.GetGlobalsAsync(Read<GlobalsRequest>(request)).WaitAsync(cancellation),
                "programs.references" => await sessions.FindReferencesAsync(Read<ReferencesRequest>(request)).WaitAsync(cancellation),
                "programs.load-symbols" => await sessions.LoadSymbolsAsync(Read<SymbolsRequest>(request)).WaitAsync(cancellation),
                "procedures.user" => await sessions.GetProcedureUserAsync(Read<ProcedureUserRequest>(request)).WaitAsync(cancellation),
                "procedures.edit" => await sessions.EditProcedureAsync(Read<EditProcedureRequest>(request)).WaitAsync(cancellation),
                "procedures.debug-trace" => await sessions.SetDebugTraceAsync(Read<DebugTraceRequest>(request)).WaitAsync(cancellation),
                "procedures.check-signature" => await sessions.CheckSignatureAsync(Read<SignatureCheckRequest>(request)).WaitAsync(cancellation),
                "procedures.mark" => await sessions.MarkProcedureAsync(Read<MarkProcedureRequest>(request)).WaitAsync(cancellation),
                "memory.mark-type" => await sessions.MarkTypeAsync(Read<MarkTypeRequest>(request)).WaitAsync(cancellation),
                "memory.dump" => await sessions.DumpMemoryAsync(Read<RangeRequest>(request)).WaitAsync(cancellation),
                "memory.read-pointer" => await sessions.ReadPointerAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "memory.image-map" => await sessions.GetImageMapAsync(Read<ImageMapRequest>(request)).WaitAsync(cancellation),
                "memory.visualizers" => SessionManager.GetVisualizers(),
                "memory.visualize" => await sessions.VisualizeAsync(Read<VisualizeRequest>(request)).WaitAsync(cancellation),
                "memory.text-encodings" => SessionManager.GetTextEncodings(),
                "programs.set-text-encoding" => await sessions.SetTextEncodingAsync(Read<SetTextEncodingRequest>(request)).WaitAsync(cancellation),
                "disassembly.register-values" => await sessions.GetInstructionRegisterValuesAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "disassembly.set-register-values" => await sessions.SetInstructionRegisterValuesAsync(Read<SetInstructionRegisterValuesRequest>(request)).WaitAsync(cancellation),
                "disassembly.jump-table" => await sessions.GetJumpTableAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "disassembly.preview-jump-table" => await sessions.PreviewJumpTableAsync(Read<PreviewJumpTableRequest>(request)).WaitAsync(cancellation),
                "disassembly.set-jump-table" => await sessions.SetJumpTableAsync(Read<SetJumpTableRequest>(request)).WaitAsync(cancellation),
                "disassembly.call-site" => await sessions.GetCallSiteAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "disassembly.set-call-site" => await sessions.SetCallSiteAsync(Read<SetCallSiteRequest>(request)).WaitAsync(cancellation),
                "procedures.register-values" => await sessions.GetRegisterValuesAsync(Read<RegisterValuesRequest>(request)).WaitAsync(cancellation),
                "procedures.set-register-values" => await sessions.SetRegisterValuesAsync(Read<SetRegisterValuesRequest>(request)).WaitAsync(cancellation),
                "jobs.start" => sessions.Start(Read<SessionRequest>(request).SessionId),
                "jobs.scan" => sessions.StartScan(Read<SessionRequest>(request).SessionId),
                "jobs.next" => sessions.StartNextPhase(Read<SessionRequest>(request).SessionId),
                "sessions.restart" => await sessions.RestartAsync(Read<RevisionRequest>(request)).WaitAsync(cancellation),
                "code.procedure" => await sessions.GetProcedureCodeAsync(Read<CodeRequest>(request)).WaitAsync(cancellation),
                "code.globals" => await sessions.GetGlobalsCodeAsync(Read<GlobalsCodeRequest>(request)).WaitAsync(cancellation),
                "code.listing" => await sessions.GetListingAsync(Read<ListingRequest>(request)).WaitAsync(cancellation),
                "code.graph" => await sessions.GetFlowGraphAsync(Read<CodeRequest>(request)).WaitAsync(cancellation),
                "code.declaration" => await sessions.GetDeclarationAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "code.checkDeclaration" => await sessions.CheckDeclarationAsync(Read<DeclarationRequest>(request)).WaitAsync(cancellation),
                "code.setDeclaration" => await sessions.SetDeclarationAsync(Read<SetDeclarationRequest>(request)).WaitAsync(cancellation),
                "code.comment" => await sessions.GetCommentAsync(Read<AddressRequest>(request)).WaitAsync(cancellation),
                "code.setComment" => await sessions.SetCommentAsync(Read<SetCommentRequest>(request)).WaitAsync(cancellation),
                "memory.markProcedures" => await sessions.MarkProceduresAsync(Read<MarkProceduresRequest>(request)).WaitAsync(cancellation),
                "memory.markTypes" => await sessions.MarkTypesAsync(Read<MarkTypesRequest>(request)).WaitAsync(cancellation),
                "memory.markStrings" => await sessions.MarkStringsAsync(Read<MarkStringsRequest>(request)).WaitAsync(cancellation),
                "memory.checkSearchArea" => await sessions.CheckSearchAreaAsync(Read<SearchAreaRequest>(request)).WaitAsync(cancellation),
                "resources.preview" => await sessions.PreviewResourceAsync(Read<ResourceRequest>(request)).WaitAsync(cancellation),
                "codeView.info" => await sessions.GetCodeViewAsync(Read<CodeViewRequest>(request)).WaitAsync(cancellation),
                "codeView.lines" => await sessions.GetCodeViewLinesAsync(Read<CodeViewLinesRequest>(request)).WaitAsync(cancellation),
                "codeView.locate" => await sessions.LocateInCodeViewAsync(Read<CodeViewLocateRequest>(request)).WaitAsync(cancellation),
                "codeView.sync" => await sessions.SyncCodeViewAsync(Read<CodeViewSyncRequest>(request)).WaitAsync(cancellation),
                "code.setLabel" => await sessions.SetBlockLabelAsync(Read<SetBlockLabelRequest>(request)).WaitAsync(cancellation),
                "sessions.diagnostics" => sessions.GetDiagnostics(Read<DiagnosticsRequest>(request)),
                "jobs.get" => sessions.GetJob(Read<JobRequest>(request).JobId),
                "jobs.cancel" => sessions.Cancel(Read<JobRequest>(request).JobId),
                "procedures.list" => sessions.GetProcedures(Read<ProcedureRequest>(request)),
                "procedures.get" => await sessions.GetProcedureAsync(Read<ProcedureDetailRequest>(request)).WaitAsync(cancellation),
                "procedures.edit-many" => await sessions.EditProceduresAsync(Read<EditProceduresRequest>(request)).WaitAsync(cancellation),
                "procedures.get-many" => await sessions.GetProcedureSourcesAsync(Read<ProcedureSourcesRequest>(request)).WaitAsync(cancellation),
                "code.setComments" => await sessions.SetCommentsAsync(Read<SetCommentsRequest>(request)).WaitAsync(cancellation),
                "code.setDeclarations" => await sessions.SetDeclarationsAsync(Read<SetDeclarationsRequest>(request)).WaitAsync(cancellation),
                "procedures.rename" => await sessions.RenameProcedureAsync(Read<RenameProcedureRequest>(request)).WaitAsync(cancellation),
                "procedures.signature" => await sessions.EditProcedureSignatureAsync(Read<EditProcedureSignatureRequest>(request)).WaitAsync(cancellation),
                "memory.map" => await sessions.GetMemoryMapAsync(Read<ProgramRequest>(request)).WaitAsync(cancellation),
                "memory.read" => await sessions.ReadMemoryAsync(Read<MemoryRequest>(request)).WaitAsync(cancellation),
                "memory.search" => await sessions.SearchMemoryAsync(Read<SearchRequest>(request)).WaitAsync(cancellation),
                "disassembly.read" => await sessions.GetDisassemblyAsync(Read<DisassemblyRequest>(request)).WaitAsync(cancellation),
                "callgraph.hierarchy" => await sessions.GetCallHierarchyAsync(Read<CallHierarchyRequest>(request)).WaitAsync(cancellation),
                "callgraph.read" => await sessions.GetCallGraphAsync(Read<CallGraphRequest>(request)).WaitAsync(cancellation),
                "resources.list" => await sessions.ListResourcesAsync(Read<ResourceListRequest>(request)).WaitAsync(cancellation),
                "resources.read" => await sessions.ReadResourceAsync(Read<ResourceRequest>(request)).WaitAsync(cancellation),
                "imports.list" => await sessions.GetImportsAsync(Read<ImportListRequest>(request)).WaitAsync(cancellation),
                "outputs.list" => sessions.ListOutputs(Read<SessionRequest>(request).SessionId),
                "outputs.read" => sessions.GetOutput(Read<OutputRequest>(request)),
                _ => throw new RequestException("UnknownMethod", "The requested method is not supported.")
            };
            response = new(WireProtocol.Version, requestId, JsonSerializer.SerializeToElement(result, WireProtocol.Json), null);
            shutdown = request.Method == "host.shutdown";
        }
        catch (RequestException exception)
        {
            response = Failure(requestId, exception.Code, exception.Message);
        }
        catch (JsonException exception)
        {
            response = Failure(requestId, "InvalidRequest", exception.Message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            response = Failure(requestId, "HostStopping", "The host is shutting down.");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Request {requestId} failed: {exception}");
            response = Failure(requestId, "EngineError", exception.Message);
        }
        replies.Enqueue(new(identity, response, shutdown));
    }

    private static readonly string? EngineVersion = typeof(Reko.Core.Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Reko.Core.Program).Assembly.GetName().Version?.ToString();

    private static RpcResponse Failure(Guid id, string code, string message) => new(WireProtocol.Version, id, null, new(code, message));
    private static T Read<T>(RpcRequest request)
    {
        if (request.Parameters.ValueKind != JsonValueKind.Object)
            throw new RequestException("InvalidRequest", "Request parameters must be an object.");
        return request.Parameters.Deserialize<T>(WireProtocol.Json)
            ?? throw new RequestException("InvalidRequest", "Request parameters must not be null.");
    }
}
