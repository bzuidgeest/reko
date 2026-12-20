using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using NetMQ;
using NetMQ.Sockets;
using Reko.Modern.Protocol;

namespace Reko.Modern.Client;

public sealed class HostException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class HostClient
{
    private readonly ConnectionOptions? explicitConnection;
    private readonly SharedHost? registry;
    private volatile SharedHost.Registration? registration;
    private readonly TimeSpan timeout;
    public Guid? SharedInstanceId => registration?.InstanceId;

    internal HostClient(SharedHost registry, SharedHost.Registration registration)
    {
        this.registry = registry;
        this.registration = registration;
        timeout = TimeSpan.FromSeconds(30);
    }

    public HostClient(ConnectionOptions connection, TimeSpan? timeout = null)
    {
        connection.Validate();
        explicitConnection = connection;
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (this.timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public Task<bool> ShutdownAsync(Guid instanceId, CancellationToken token = default) =>
        CallAsync<bool>("host.shutdown", new HostShutdown(instanceId), token);
    public Task<HostInfo> GetHostInfoAsync(CancellationToken token = default) =>
        CallAsync<HostInfo>("host.info", new { }, token);
    public Task<OpenResult> OpenOrBrowseAsync(OpenBinaryRequest request, CancellationToken token = default) =>
        CallAsync<OpenResult>(request.ProjectPath is null ? "sessions.open-or-browse" : "sessions.create-or-browse", request, token);

    public Task<SessionInfo> OpenAsync(OpenBinaryRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>(request.ProjectPath is null ? "sessions.open" : "sessions.create", request, token);

    public Task<SymbolCatalog> GetSymbolSourcesAsync(CancellationToken token = default) =>
        CallAsync<SymbolCatalog>("host.symbol-sources", new { }, token);

    public Task<SymbolProvider[]> GetSymbolClassesAsync(SymbolAssembly request, CancellationToken token = default) =>
        CallAsync<SymbolProvider[]>("host.symbol-classes", request, token);

    public Task<DeclarationCheck> CheckTypeAsync(string type, CancellationToken token = default) =>
        CallAsync<DeclarationCheck>("types.check", new TypeCheckRequest(type), token);

    public Task<StructurePreview> PreviewStructureAsync(StructureDraft request, CancellationToken token = default) =>
        CallAsync<StructurePreview>("types.preview", request, token);

    public Task<FormatCatalog> GetFormatsAsync(CancellationToken token = default) =>
        CallAsync<FormatCatalog>("host.formats", new { }, token);
    public Task<StateSnapshot> GetStateAsync(CancellationToken token = default) =>
        CallAsync<StateSnapshot>("state.snapshot", new { }, token);
    public Task<ChangeBatch> GetChangesAsync(ChangeRequest request, CancellationToken token = default) =>
        CallAsync<ChangeBatch>("state.changes", request, token);
    public Task<SessionInfo> OpenRawAsync(string path, RawImageOptions options, CancellationToken token = default, string? projectPath = null) =>
        OpenAsync(new(path, options, ProjectPath: projectPath), token);
    public Task<SessionInfo> EditProceduresAsync(EditProceduresRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.edit-many", request, token);
    public Task<ProcedureDetail[]> GetProcedureSourcesAsync(ProcedureSourcesRequest request, CancellationToken token = default) =>
        CallAsync<ProcedureDetail[]>("procedures.get-many", request, token);
    public Task<SessionInfo> SetCommentsAsync(SetCommentsRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("code.setComments", request, token);
    public Task<SessionInfo> SetDeclarationsAsync(SetDeclarationsRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("code.setDeclarations", request, token);
    public Task<SessionInfo> RenameProcedureAsync(RenameProcedureRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.rename", request, token);
    public Task<SessionInfo> EditProcedureSignatureAsync(EditProcedureSignatureRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.signature", request, token);
    public Task<SessionInfo> SetAnalysisOptionsAsync(SetAnalysisOptionsRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.analysis-options", request, token);
    public Task<SavedProject> SaveProjectAsync(SaveProjectRequest request, CancellationToken token = default) =>
        CallAsync<SavedProject>("sessions.save-project", request, token);
    public Task<SessionInfo> CloseSessionAsync(CloseSessionRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.close", request, token);
    public Task<SessionInfo> OpenAssemblerAsync(string path, string architecture, string? loadAddress = null,
        CancellationToken token = default, string? projectPath = null) =>
        OpenAsync(new(path, AssemblerArchitecture: architecture, AssemblerLoadAddress: loadAddress, ProjectPath: projectPath), token);
    public Task<AssemblerCatalog> GetAssemblersAsync(CancellationToken token = default) =>
        CallAsync<AssemblerCatalog>("host.assemblers", new { }, token);
    public Task<SessionInfo> CreateScriptAsync(NewScriptRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.new-script", request, token);
    public Task<ProjectFileText> ReadProjectFileAsync(ProjectFileRequest request, CancellationToken token = default) =>
        CallAsync<ProjectFileText>("sessions.read-file", request, token);
    public Task<SessionInfo> WriteScriptAsync(WriteScriptRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.write-script", request, token);
    public Task<ProgramProperties> GetProgramPropertiesAsync(ProgramPropertiesRequest request, CancellationToken token = default) =>
        CallAsync<ProgramProperties>("programs.properties", request, token);
    public Task<SessionInfo> SetOnLoadScriptAsync(SetOnLoadScriptRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("programs.set-on-load-script", request, token);
    public Task<SessionInfo> SetProgramPropertiesAsync(SetProgramPropertiesRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("programs.set-properties", request, token);
    public Task<SegmentInfo[]> GetSegmentsAsync(ProgramRequest request, CancellationToken token = default) =>
        CallAsync<SegmentInfo[]>("programs.segments", request, token);
    public Task<ProcedurePage> GetSegmentProceduresAsync(SegmentProcedureRequest request, CancellationToken token = default) =>
        CallAsync<ProcedurePage>("programs.segment-procedures", request, token);
    public Task<GlobalsPage> GetGlobalsAsync(GlobalsRequest request, CancellationToken token = default) =>
        CallAsync<GlobalsPage>("programs.globals", request, token);
    public Task<SearchPage> FindReferencesAsync(ReferencesRequest request, CancellationToken token = default) =>
        CallAsync<SearchPage>("programs.references", request, token);
    public Task<SymbolList> LoadSymbolsAsync(SymbolsRequest request, CancellationToken token = default) =>
        CallAsync<SymbolList>("programs.load-symbols", request, token);
    public Task<RegisterValues> GetRegisterValuesAsync(RegisterValuesRequest request, CancellationToken token = default) =>
        CallAsync<RegisterValues>("procedures.register-values", request, token);
    public Task<SessionInfo> SetRegisterValuesAsync(SetRegisterValuesRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.set-register-values", request, token);
    public Task<ProcedureUser> GetProcedureUserAsync(ProcedureUserRequest request, CancellationToken token = default) =>
        CallAsync<ProcedureUser>("procedures.user", request, token);
    public Task<SessionInfo> EditProcedureAsync(EditProcedureRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.edit", request, token);
    public Task<SessionInfo> SetDebugTraceAsync(DebugTraceRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.debug-trace", request, token);
    public Task<SignatureCheck> CheckSignatureAsync(SignatureCheckRequest request, CancellationToken token = default) =>
        CallAsync<SignatureCheck>("procedures.check-signature", request, token);
    public Task<SessionInfo> MarkProcedureAsync(MarkProcedureRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.mark", request, token);
    public Task<MarkedItem> MarkTypeAsync(MarkTypeRequest request, CancellationToken token = default) =>
        CallAsync<MarkedItem>("memory.mark-type", request, token);
    public Task<DumpText> DumpMemoryAsync(RangeRequest request, CancellationToken token = default) =>
        CallAsync<DumpText>("memory.dump", request, token);
    public Task<string> ReadPointerAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<string>("memory.read-pointer", request, token);
    public Task<ImageMapView> GetImageMapAsync(ImageMapRequest request, CancellationToken token = default) =>
        CallAsync<ImageMapView>("memory.image-map", request, token);
    public Task<VisualizerInfo[]> GetVisualizersAsync(CancellationToken token = default) =>
        CallAsync<VisualizerInfo[]>("memory.visualizers", new { }, token);
    public Task<Visualization> VisualizeAsync(VisualizeRequest request, CancellationToken token = default) =>
        CallAsync<Visualization>("memory.visualize", request, token);
    public Task<TextEncodingInfo[]> GetTextEncodingsAsync(CancellationToken token = default) =>
        CallAsync<TextEncodingInfo[]>("memory.text-encodings", new { }, token);
    public Task<SessionInfo> SetTextEncodingAsync(SetTextEncodingRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("programs.set-text-encoding", request, token);
    public Task<InstructionRegisterValues> GetInstructionRegisterValuesAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<InstructionRegisterValues>("disassembly.register-values", request, token);
    public Task<SessionInfo> SetInstructionRegisterValuesAsync(SetInstructionRegisterValuesRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("disassembly.set-register-values", request, token);
    public Task<JumpTableInfo> GetJumpTableAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<JumpTableInfo>("disassembly.jump-table", request, token);
    public Task<JumpTableEntry[]> PreviewJumpTableAsync(PreviewJumpTableRequest request, CancellationToken token = default) =>
        CallAsync<JumpTableEntry[]>("disassembly.preview-jump-table", request, token);
    public Task<SessionInfo> SetJumpTableAsync(SetJumpTableRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("disassembly.set-jump-table", request, token);
    public Task<CallSiteInfo> GetCallSiteAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<CallSiteInfo>("disassembly.call-site", request, token);
    public Task<SessionInfo> SetCallSiteAsync(SetCallSiteRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("disassembly.set-call-site", request, token);
    public Task<ProcedureDetail> GetProcedureAsync(ProcedureDetailRequest request, CancellationToken token = default) =>
        CallAsync<ProcedureDetail>("procedures.get", request, token);
    public Task<MemoryRegionInfo[]> GetMemoryMapAsync(Guid sessionId, Guid programId, CancellationToken token = default) =>
        CallAsync<MemoryRegionInfo[]>("memory.map", new ProgramRequest(sessionId, programId), token);
    public Task<MemoryChunk> ReadMemoryAsync(MemoryRequest request, CancellationToken token = default) =>
        CallAsync<MemoryChunk>("memory.read", request, token);
    public Task<DisassemblyPage> GetDisassemblyAsync(DisassemblyRequest request, CancellationToken token = default) =>
        CallAsync<DisassemblyPage>("disassembly.read", request, token);
    public Task<SearchPage> SearchMemoryAsync(SearchRequest request, CancellationToken token = default) =>
        CallAsync<SearchPage>("memory.search", request, token);
    public Task<CallHierarchyPage> GetCallHierarchyAsync(CallHierarchyRequest request, CancellationToken token = default) =>
        CallAsync<CallHierarchyPage>("callgraph.hierarchy", request, token);
    public Task<CallGraphPage> GetCallGraphAsync(CallGraphRequest request, CancellationToken token = default) =>
        CallAsync<CallGraphPage>("callgraph.read", request, token);
    public Task<ResourcePage> GetResourcesAsync(ResourceListRequest request, CancellationToken token = default) =>
        CallAsync<ResourcePage>("resources.list", request, token);
    public Task<ResourceChunk> ReadResourceAsync(ResourceRequest request, CancellationToken token = default) =>
        CallAsync<ResourceChunk>("resources.read", request, token);
    public Task<ImportPage> GetImportsAsync(ImportListRequest request, CancellationToken token = default) =>
        CallAsync<ImportPage>("imports.list", request, token);
    public Task<SessionInfo[]> ListSessionsAsync(CancellationToken token = default) =>
        CallAsync<SessionInfo[]>("sessions.list", new { }, token);
    public Task<SessionInfo> OpenBinaryAsync(string path, CancellationToken token = default, string? projectPath = null) =>
        OpenAsync(new(path, ProjectPath: projectPath), token);
    public Task<SessionInfo> GetSessionAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.get", new SessionRequest(sessionId), token);
    public Task<SignatureDirectory> GetSignatureDirectoryAsync(CancellationToken token = default) =>
        CallAsync<SignatureDirectory>("host.signature-directory", new { }, token);
    public Task<SignatureDirectory> SetSignatureDirectoryAsync(SignatureDirectoryEdit edit, CancellationToken token = default) =>
        CallAsync<SignatureDirectory>("host.set-signature-directory", edit, token);
    public Task<LibraryCatalog> GetLibrariesAsync(Guid id, CancellationToken token = default) =>
        CallAsync<LibraryCatalog>("sessions.libraries", new SessionRequest(id), token);
    public Task<SessionInfo> EditLibraryAsync(LibraryEditRequest edit, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.edit-library", edit, token);
    public Task<ProjectDetails> GetProjectDetailsAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<ProjectDetails>("sessions.project-details", new SessionRequest(sessionId), token);
    public Task<SessionInfo> EditProjectInputAsync(ProjectInputRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.edit-input", request, token);
    public Task<JobInfo> DecompileAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.start", new SessionRequest(sessionId), token);
    public Task<JobInfo> ScanAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.scan", new SessionRequest(sessionId), token);
    public Task<JobInfo> NextPhaseAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.next", new SessionRequest(sessionId), token);
    public Task<SessionInfo> RestartAsync(RevisionRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.restart", request, token);
    public Task<ProcedureCode> GetProcedureCodeAsync(CodeRequest request, CancellationToken token = default) =>
        CallAsync<ProcedureCode>("code.procedure", request, token);
    public Task<CodeText> GetGlobalsCodeAsync(GlobalsCodeRequest request, CancellationToken token = default) =>
        CallAsync<CodeText>("code.globals", request, token);
    public Task<ListingPage> GetListingAsync(ListingRequest request, CancellationToken token = default) =>
        CallAsync<ListingPage>("code.listing", request, token);
    public Task<FlowGraph> GetFlowGraphAsync(CodeRequest request, CancellationToken token = default) =>
        CallAsync<FlowGraph>("code.graph", request, token);
    public Task<DeclarationInfo> GetDeclarationAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<DeclarationInfo>("code.declaration", request, token);
    public Task<DeclarationCheck> CheckDeclarationAsync(DeclarationRequest request, CancellationToken token = default) =>
        CallAsync<DeclarationCheck>("code.checkDeclaration", request, token);
    public Task<SessionInfo> SetDeclarationAsync(SetDeclarationRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("code.setDeclaration", request, token);
    public Task<CommentInfo> GetCommentAsync(AddressRequest request, CancellationToken token = default) =>
        CallAsync<CommentInfo>("code.comment", request, token);
    public Task<SessionInfo> SetCommentAsync(SetCommentRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("code.setComment", request, token);
    public Task<SessionInfo> SetBlockLabelAsync(SetBlockLabelRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("code.setLabel", request, token);
    public Task<CodeViewInfo> GetCodeViewAsync(CodeViewRequest request, CancellationToken token = default) =>
        CallAsync<CodeViewInfo>("codeView.info", request, token);
    public Task<CodeText> GetCodeViewLinesAsync(CodeViewLinesRequest request, CancellationToken token = default) =>
        CallAsync<CodeText>("codeView.lines", request, token);
    public Task<CodeViewPosition> LocateInCodeViewAsync(CodeViewLocateRequest request, CancellationToken token = default) =>
        CallAsync<CodeViewPosition>("codeView.locate", request, token);
    public Task<CodeViewPosition> SyncCodeViewAsync(CodeViewSyncRequest request, CancellationToken token = default) =>
        CallAsync<CodeViewPosition>("codeView.sync", request, token);
    public Task<SessionInfo> MarkProceduresAsync(MarkProceduresRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("memory.markProcedures", request, token);
    public Task<SessionInfo> MarkTypesAsync(MarkTypesRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("memory.markTypes", request, token);
    public Task<SessionInfo> MarkStringsAsync(MarkStringsRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("memory.markStrings", request, token);
    public Task<SearchAreaCheck> CheckSearchAreaAsync(SearchAreaRequest request, CancellationToken token = default) =>
        CallAsync<SearchAreaCheck>("memory.checkSearchArea", request, token);
    public Task<ResourcePreviewInfo> PreviewResourceAsync(ResourceRequest request, CancellationToken token = default) =>
        CallAsync<ResourcePreviewInfo>("resources.preview", request, token);
    public Task<DiagnosticReport> GetDiagnosticsAsync(DiagnosticsRequest request, CancellationToken token = default) =>
        CallAsync<DiagnosticReport>("sessions.diagnostics", request, token);
    public Task<JobInfo> GetJobAsync(Guid jobId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.get", new JobRequest(jobId), token);
    public Task<JobInfo> CancelJobAsync(Guid jobId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.cancel", new JobRequest(jobId), token);
    public Task<ProcedurePage> GetProceduresAsync(Guid sessionId, int offset = 0, int count = 200, CancellationToken token = default) =>
        GetProceduresAsync(new ProcedureRequest(sessionId, offset, count), token);
    public Task<ProcedurePage> GetProceduresAsync(ProcedureRequest request, CancellationToken token = default) =>
        CallAsync<ProcedurePage>("procedures.list", request, token);
    public Task<OutputInfo[]> ListOutputsAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<OutputInfo[]>("outputs.list", new SessionRequest(sessionId), token);
    public Task<OutputChunk> GetOutputAsync(Guid sessionId, Guid outputId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, CancellationToken token = default) =>
        CallAsync<OutputChunk>("outputs.read", new OutputRequest(sessionId, outputId, offset, count), token);

    public async IAsyncEnumerable<HostStateUpdate> WatchStateAsync(
        [EnumeratorCancellation] CancellationToken cancellation = default, StateSnapshot? initial = null)
    {
        StateSnapshot? state = initial;
        var delay = 250;
        while (!cancellation.IsCancellationRequested)
        {
            string? error = null;
            StateSnapshot? update = null;
            try
            {
                if (state is null)
                    update = await GetStateAsync(cancellation);
                else
                {
                    var wait = (int) Math.Clamp(timeout.TotalMilliseconds / 2, 0, 1000);
                    var batch = await GetChangesAsync(new(state.InstanceId, state.Sequence, WaitMilliseconds: wait), cancellation);
                    if (batch.RequiresSnapshot || batch.Changes.Count > 0)
                        update = await GetStateAsync(cancellation);
                }
                delay = 250;
            }
            catch (Exception exception) when (exception is TimeoutException or NetMQException
                || exception is HostException { Code: "HostStopping" or "HostUnavailable" })
            {
                error = exception.Message;
                state = null;
            }
            if (error is not null)
            {
                yield return new(null, error);
                await Task.Delay(delay, cancellation);
                delay = Math.Min(delay * 2, 5000);
            }
            else if (update is not null)
            {
                state = update;
                yield return new(update, null);
            }
        }
    }

    public async Task<JobInfo> WaitForJobAsync(Guid jobId, CancellationToken token = default)
    {
        while (true)
        {
            var job = await GetJobAsync(jobId, token);
            if (job.State is JobState.Completed or JobState.Failed or JobState.Cancelled)
                return job;
            await Task.Delay(250, token);
        }
    }

    public Task<T> CallAsync<T>(string method, object parameters, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            // Resolve before sending. Keep one immutable endpoint/token pair for the entire call.
            SharedHost.Registration? target = null;
            if (registry is not null)
            {
                target = await registry.ResolveAsync(registration, token)
                    ?? throw new HostException("HostUnavailable", "Waiting for the Reko host to reconnect.");
                registration = target;
            }
            token.ThrowIfCancellationRequested();
            var connection = target?.Connection ?? explicitConnection!;
            var request = new RpcRequest(WireProtocol.Version, Guid.NewGuid(), connection.AccessToken,
                method, JsonSerializer.SerializeToElement(parameters, WireProtocol.Json));
            using var socket = new DealerSocket();
            socket.Options.Linger = TimeSpan.Zero;
            socket.Connect(connection.Endpoint);
            if (!socket.TrySendFrame(timeout, JsonSerializer.Serialize(request, WireProtocol.Json)))
                throw new TimeoutException("The host request could not be sent.");

            var clock = Stopwatch.StartNew();
            var nextCheck = TimeSpan.FromMilliseconds(500);
            while (clock.Elapsed < timeout)
            {
                token.ThrowIfCancellationRequested();
                if (registry is not null && clock.Elapsed >= nextCheck)
                {
                    if (registry.ReadRegistration() != target)
                        throw new HostException("HostUnavailable", "The Reko host changed during the request. It may have been accepted and was not retried.");
                    nextCheck = clock.Elapsed + TimeSpan.FromMilliseconds(500);
                }
                if (!socket.TryReceiveFrameString(TimeSpan.FromMilliseconds(100), out var frame))
                    continue;
                var response = JsonSerializer.Deserialize<RpcResponse>(frame, WireProtocol.Json)
                    ?? throw new HostException("InvalidResponse", "The host returned an empty response.");
                if (response.Version != WireProtocol.Version || response.RequestId != request.RequestId)
                    throw new HostException("InvalidResponse", "The host response version or request ID does not match.");
                if (response.Error is { } error)
                    throw new HostException(error.Code, error.Message);
                if (response.Result is not { } result)
                    throw new HostException("InvalidResponse", "The host response has no result.");
                return result.Deserialize<T>(WireProtocol.Json)
                    ?? throw new HostException("InvalidResponse", "The host returned a null result.");
            }
            throw new TimeoutException("The host did not respond. The request may already have been accepted; it was not retried.");
        }, token);
}
