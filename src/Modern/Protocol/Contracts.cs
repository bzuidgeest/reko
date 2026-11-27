using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reko.Modern.Protocol;

public static class WireProtocol
{
    public const int Version = 1;
    public const string DefaultEndpoint = "tcp://127.0.0.1:41417";
    public const int MaximumChunkLength = 65536;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed record RpcRequest(int Version, Guid RequestId, string AccessToken, string Method, JsonElement Parameters);
public sealed record RpcResponse(int Version, Guid RequestId, JsonElement? Result, RpcError? Error);
public sealed record RpcError(string Code, string Message);

public sealed record HostInfo(int ProtocolVersion, string EngineDirectory, Guid InstanceId, string? EngineVersion = null);
public sealed record RawImageOptions(string Architecture, string Platform, string LoadAddress, string EntryPoint);
public sealed record OpenBinaryRequest(string Path, RawImageOptions? Raw = null, string? AssemblerArchitecture = null,
    string? AssemblerLoadAddress = null);
public sealed record SessionRequest(Guid SessionId);
public sealed record CloseSessionRequest(Guid SessionId, long ExpectedRevision);
public sealed record SaveProjectRequest(Guid SessionId, string? Path, long ExpectedRevision);
public sealed record SavedProject(string Path, long Revision);
public sealed record NewScriptRequest(Guid SessionId, string Path, long ExpectedRevision);
public sealed record ProjectFileRequest(Guid SessionId, string Path);
public sealed record ProjectFileText(string Path, string Text, long Revision);
public sealed record WriteScriptRequest(Guid SessionId, string Path, string Text, long ExpectedRevision);
public sealed record ProgramPropertiesRequest(Guid SessionId, Guid ProgramId);
public sealed record HeuristicInfo(string Id, string Title, string Description, bool Analysis);
public sealed record ProgramProperties(Guid ProgramId, string Name, string Path, string Architecture, string ArchitectureDescription,
    string Platform, string PlatformDescription, string? OutputFilePolicy, IReadOnlyList<string> Heuristics,
    bool OnLoadScriptEnabled, string? OnLoadScript, IReadOnlyList<string> AvailablePlatforms,
    IReadOnlyList<HeuristicInfo> AvailableHeuristics, long Revision, string? TextEncoding = null,
    IReadOnlyList<string>? Architectures = null);
public sealed record SetProgramPropertiesRequest(Guid SessionId, Guid ProgramId, string Platform, string? OutputFilePolicy,
    IReadOnlyList<string> Heuristics, bool OnLoadScriptEnabled, string? OnLoadScript, long ExpectedRevision);
public sealed record RegisterValue(string Register, string Value);
public sealed record RegisterValuesRequest(Guid SessionId, Guid ProcedureId);
public sealed record RegisterValues(Guid ProcedureId, IReadOnlyList<RegisterValue> Values, IReadOnlyList<string> Registers, long Revision);
public sealed record SetRegisterValuesRequest(Guid SessionId, Guid ProcedureId, IReadOnlyList<RegisterValue> Values, long ExpectedRevision);
public sealed record SegmentInfo(MemoryRegionInfo Region, int ProcedureCount, int GlobalCount);
public sealed record SegmentProcedureRequest(Guid SessionId, Guid ProgramId, string SegmentAddress, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record GlobalsRequest(Guid SessionId, Guid ProgramId, string SegmentAddress, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record GlobalInfo(string Address, string Name, string Type, int Size, string Value);
public sealed record GlobalsPage(IReadOnlyList<GlobalInfo> Items, int Total, int? NextOffset, long Revision);
public sealed record ReferencesRequest(Guid SessionId, Guid ProgramId, string Address, int Offset = 0, int Count = 100, long? ExpectedRevision = null);
public sealed record SymbolsRequest(Guid SessionId, Guid ProgramId, string Path);
public sealed record SymbolInfo(string? Address, string? Name, string Type);
public sealed record SymbolList(string Path, string Source, IReadOnlyList<SymbolInfo> Items, int Total);
public sealed record JobRequest(Guid JobId);
public enum ProcedureFilter { All, Roots, Leaves }
public enum ProcedureSort { Address, Name, Segment }
public sealed record ProcedureRequest(Guid SessionId, int Offset = 0, int Count = 200, long? ExpectedRevision = null, string? Filter = null,
    ProcedureFilter BaseFilter = ProcedureFilter.All, ProcedureSort SortBy = ProcedureSort.Address, bool Descending = false);
public sealed record OutputRequest(Guid SessionId, Guid OutputId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);

public sealed record ProgramInfo(Guid Id, string Name, string Architecture);
public sealed record ProgramDetails(Guid Id, string Name, string Architecture, string Platform, string Path);
public sealed record ProjectDetails(Guid SessionId, string InputPath, IReadOnlyList<ProgramDetails> Programs,
    IReadOnlyList<string> MetadataFiles, IReadOnlyList<string> ScriptFiles, long Revision);
public enum ProjectInputKind { Binary, Metadata, Script }
public sealed record ProjectInputRequest(Guid SessionId, ProjectInputKind Kind, string Path, bool Add, long ExpectedRevision);
public enum AnalysisStage { Initial, Scanned, Completed }
public sealed record SessionInfo(Guid Id, string InputPath, IReadOnlyList<ProgramInfo> Programs, Guid? JobId, long Revision = 1,
    AnalysisOptions? AnalysisOptions = null, AnalysisStage AnalysisStage = AnalysisStage.Initial, string? ProjectPath = null,
    bool IsAssembled = false);
public sealed record ProcedureInfo(Guid Id, Guid ProgramId, string Name, string Address, string? Signature = null,
    string? Segment = null, bool IsRoot = false, bool IsLeaf = false, bool DebugTrace = false)
{
    public string DecoratedName => DebugTrace ? Name + " (D)" : Name;
}
public sealed record ProcedureUserRequest(Guid SessionId, Guid ProcedureId);
public sealed record ProcedureUser(Guid ProcedureId, string Name, string? Signature, bool Decompile, bool Allocator,
    bool Terminates, bool IsAlloca, string? VarargsParser, bool DebugTrace, long Revision);
public sealed record EditProcedureRequest(Guid SessionId, Guid ProcedureId, string Name, string? Signature, bool Decompile,
    bool Allocator, bool Terminates, bool IsAlloca, string? VarargsParser, long ExpectedRevision);
public sealed record DebugTraceRequest(Guid SessionId, Guid ProcedureId, bool Enabled, long ExpectedRevision);
public sealed record SignatureCheckRequest(Guid SessionId, Guid ProgramId, string Signature);
public sealed record SignatureCheck(bool Valid, string? Name, string? Error);
public sealed record MarkProcedureRequest(Guid SessionId, Guid ProgramId, string Address, string? Architecture, long ExpectedRevision);
public sealed record ProcedurePage(IReadOnlyList<ProcedureInfo> Items, int Total, int? NextOffset, long Revision = 0);
public sealed record OutputInfo(Guid Id, string Name, int Length, Guid ProgramId);
public sealed record OutputChunk(Guid OutputId, string Text, int Offset, int? NextOffset, long Revision = 0);
public sealed record DiagnosticInfo(string Severity, string Message, string? Location);

public enum JobState { Queued, Running, Completed, Failed, Cancelled }

public sealed record JobInfo(
    Guid Id,
    Guid SessionId,
    JobState State,
    string Stage,
    string? Error,
    IReadOnlyList<DiagnosticInfo> Diagnostics,
    int OmittedDiagnostics);

public sealed record JobStatus(Guid Id, JobState State, string Stage, string? Error);
public sealed record SessionSnapshot(SessionInfo Session, JobStatus? Job, int ProcedureCount, IReadOnlyList<OutputInfo> Outputs);
public sealed record StateSnapshot(Guid InstanceId, long Sequence, IReadOnlyList<SessionSnapshot> Sessions);
public sealed record ChangeRequest(Guid InstanceId, long AfterSequence, int Count = 200, int WaitMilliseconds = 1000);
public sealed record StateChange(long Sequence, string Kind, Guid SessionId, long Revision);
public sealed record ChangeBatch(Guid InstanceId, long Sequence, IReadOnlyList<StateChange> Changes, bool RequiresSnapshot);
public sealed record HostStateUpdate(StateSnapshot? Snapshot, string? ConnectionError);
public sealed record RenameProcedureRequest(Guid SessionId, Guid ProcedureId, string Name, long ExpectedRevision);
public sealed record EditProcedureSignatureRequest(Guid SessionId, Guid ProcedureId, string Signature, long ExpectedRevision);
public sealed record ProcedureDetailRequest(Guid SessionId, Guid ProcedureId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);
public sealed record ProcedureDetail(ProcedureInfo Procedure, OutputChunk Source);
public sealed record ProgramRequest(Guid SessionId, Guid ProgramId);
public sealed record AnalysisOptions(bool ExtractResources = false);
public sealed record SetAnalysisOptionsRequest(Guid SessionId, AnalysisOptions Options, long ExpectedRevision);
public enum SearchMode { Text, Pattern }
public sealed record SearchRequest(Guid SessionId, Guid ProgramId, string Query, int Offset = 0, int Count = 100, long? ExpectedRevision = null,
    SearchMode Mode = SearchMode.Text);
public sealed record SearchHit(string Address, string Preview);
public sealed record SearchPage(IReadOnlyList<SearchHit> Items, int Total, int? NextOffset, long Revision);
public sealed record CallGraphRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record CallGraphNode(Guid ProcedureId, string Name, string Address);
public sealed record CallGraphEdge(Guid CallerId, Guid CalleeId);
public sealed record CallGraphPage(IReadOnlyList<CallGraphNode> Nodes, IReadOnlyList<CallGraphEdge> Edges, int Total, int? NextOffset, long Revision);
public sealed record ResourceListRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record ResourcePage(IReadOnlyList<ResourceInfo> Items, int Total, int? NextOffset, long Revision);
public sealed record ResourceInfo(Guid Id, Guid ProgramId, string Name, string Path, string? Type, string? FileExtension, int Length);
public sealed record ResourceRequest(Guid SessionId, Guid ProgramId, Guid ResourceId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);
public sealed record ResourceChunk(Guid ResourceId, byte[] Bytes, int Offset, int? NextOffset, long Revision);
public sealed record MemoryRegionInfo(string Name, string Address, long Length, string Access, int UnitBits);
// Offset is added to Address by the host, so frontends never perform architecture-specific address arithmetic.
public sealed record MemoryRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 256, long? ExpectedRevision = null, long Offset = 0);
// Kinds holds one character per byte: 'c' code, 'd' typed data, 'u' unknown. Text is decoded with the program's text encoding.
public sealed record MemoryRow(string Address, byte[] Bytes, string? Text = null, string? Kinds = null, IReadOnlyList<string>? Addresses = null);
public sealed record MemoryLabel(string Address, string Name);
public sealed record MemoryChunk(string Address, byte[] Bytes, string? NextAddress, long Revision, IReadOnlyList<MemoryRow>? Rows = null,
    string? PreviousAddress = null, IReadOnlyList<MemoryLabel>? Labels = null);
public sealed record AddressRequest(Guid SessionId, Guid ProgramId, string Address);
public sealed record RangeRequest(Guid SessionId, Guid ProgramId, string Start, string End);
public sealed record DumpText(string Text);
public sealed record MarkTypeRequest(Guid SessionId, Guid ProgramId, string Address, string? EndAddress, string Type, long ExpectedRevision);
public sealed record MarkedItem(string Address, int Size, string Type, string NextAddress, long Revision);
public sealed record ImageMapRequest(Guid SessionId, Guid ProgramId, long BytesPerCell, int MaxCells = 8192, string? Mark = null);
// Cells holds one character per cell: 'c' code, 'd' typed data, 'u' unknown.
public sealed record ImageMapSegment(string Name, string Address, long Length, string Cells);
public sealed record ImageMapView(IReadOnlyList<ImageMapSegment> Segments, long BytesPerCell, long Revision,
    int? MarkSegment = null, long? MarkCell = null);
public sealed record VisualizerInfo(string Id, string Title, int DefaultLineLength, int DefaultZoom);
public sealed record VisualizeRequest(Guid SessionId, Guid ProgramId, string Visualizer, string Address, int Length);
public sealed record VisualAnnotationInfo(string Address, string Text, long Offset);
// Colors are ARGB values per byte; 0 marks bytes the visualizer does not render.
public sealed record Visualization(string Address, int[] Colors, IReadOnlyList<VisualAnnotationInfo> Annotations, string? NextAddress);
public sealed record TextEncodingInfo(string Name, string DisplayName);
public sealed record SetTextEncodingRequest(Guid SessionId, Guid ProgramId, string? Encoding, long ExpectedRevision);
public sealed record InstructionRegisterValues(string Address, IReadOnlyList<RegisterValue> Values, IReadOnlyList<string> Registers, long Revision);
public sealed record SetInstructionRegisterValuesRequest(Guid SessionId, Guid ProgramId, string Address, IReadOnlyList<RegisterValue> Values, long ExpectedRevision);
public sealed record CallSiteInfo(string Address, bool IsCall, bool NoReturn, long Revision);
public sealed record SetCallSiteRequest(Guid SessionId, Guid ProgramId, string Address, bool NoReturn, long ExpectedRevision);
public sealed record ImportListRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record ImportInfo(string Address, string? Module, string Name);
public sealed record ImportPage(IReadOnlyList<ImportInfo> Items, int Total, int? NextOffset, long Revision);
public sealed record DisassemblyRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 100, long? ExpectedRevision = null,
    string? Architecture = null, bool PcRelative = false, bool Canonical = false);
// Kind is "mnemonic", "text", "address" or "procedure"; Target is the referenced address for navigable parts.
public sealed record InstructionPart(string Text, string Kind, string? Target = null);
public sealed record InstructionInfo(string Address, byte[] Bytes, string Text, IReadOnlyList<InstructionPart>? Parts = null,
    string? Label = null, bool IsCall = false);
public sealed record DisassemblyPage(IReadOnlyList<InstructionInfo> Items, string? NextAddress, long Revision);
public sealed record FormatCatalog(IReadOnlyList<string> Architectures, IReadOnlyList<string> Platforms);
public sealed record AssemblerCatalog(IReadOnlyList<string> Architectures);
