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
public sealed record OptionChoice(string Value, string Label, string? Description = null);
public sealed record AnalysisSetting(string Name, string Label, IReadOnlyList<OptionChoice> Choices,
    string? Description = null, bool Required = false);
public sealed record ProcessorModel(string Name, IReadOnlyDictionary<string, string> Values);
public sealed record ProcessorSettings(IReadOnlyList<AnalysisSetting> Options, IReadOnlyList<ProcessorModel> Models);
public sealed record RawImageOptions(string Architecture, string Platform, string LoadAddress, string EntryPoint,
    IReadOnlyDictionary<string, string>? ProcessorOptions = null, IReadOnlyDictionary<string, string>? PlatformOptions = null);
public sealed record OpenBinaryRequest(string Path, RawImageOptions? Raw = null, string? AssemblerArchitecture = null,
    string? AssemblerLoadAddress = null, string[]? Fragments = null, string? ProjectPath = null,
    bool ReuseProject = false);
public sealed record OpenResult(SessionInfo? Session, ArchiveItem[]? Entries);
public sealed record ArchiveItem(string Name, string? Fragment, long Length, ArchiveItem[]? Children);
public sealed record SymbolProvider(string Name, string Description, string? Assembly = null);
public sealed record SymbolCatalog(SymbolProvider[] Sources, string[] Assemblies);
public sealed record SymbolAssembly(string FileName);
public sealed record TypeCheckRequest(string Type);
public sealed record StructureField(string Offset, string DataType, string Name, string Description);
public sealed record StructureDraft(string Name, StructureField[] Fields);
public sealed record StructurePreview(string Text);
public sealed record SessionRequest(Guid SessionId);
public sealed record CloseSessionRequest(Guid SessionId, long ExpectedRevision);
public sealed record SaveProjectRequest(Guid SessionId, string? Path, long ExpectedRevision);
public sealed record SavedProject(string Path, long Revision);
public sealed record NewScriptRequest(Guid SessionId, string Path, long ExpectedRevision);
public sealed record ProjectFileRequest(Guid SessionId, string Path);
public sealed record ProjectFileText(string Path, string Text, long Revision);
public sealed record WriteScriptRequest(Guid SessionId, string Path, string Text, long ExpectedRevision);
public sealed record AssemblyOutputOptions(bool ShowAddresses, bool ShowBytes, bool RenderCanonically);
public sealed record ProgramPropertiesRequest(Guid SessionId, Guid ProgramId);
public sealed record HeuristicInfo(string Id, string Title, string Description, bool Analysis);
public sealed record ProgramProperties(Guid ProgramId, string Name, string Path, string Architecture, string ArchitectureDescription,
    string Platform, string PlatformDescription, string? OutputFilePolicy, IReadOnlyList<string> Heuristics,
    bool OnLoadScriptEnabled, string? OnLoadScript, IReadOnlyList<string> AvailablePlatforms,
    IReadOnlyList<HeuristicInfo> AvailableHeuristics, long Revision, string? TextEncoding = null,
    IReadOnlyList<string>? Architectures = null,
    ProcessorSettings? ProcessorSettings = null,
    IReadOnlyDictionary<string, AnalysisSetting[]>? PlatformSettings = null,
    IReadOnlyDictionary<string, string>? ProcessorOptions = null, IReadOnlyDictionary<string, string>? PlatformOptions = null,
    AssemblyOutputOptions? AssemblyOutput = null);
public sealed record SetOnLoadScriptRequest(Guid SessionId, Guid ProgramId, bool Enabled, string? Script, long ExpectedRevision);
public sealed record SetProgramPropertiesRequest(Guid SessionId, Guid ProgramId, string Platform, string? OutputFilePolicy,
    IReadOnlyList<string> Heuristics, bool OnLoadScriptEnabled, string? OnLoadScript, long ExpectedRevision,
    IReadOnlyDictionary<string, string>? ProcessorOptions = null, IReadOnlyDictionary<string, string>? PlatformOptions = null,
    AssemblyOutputOptions? AssemblyOutput = null);
public sealed record RegisterValue(string Register, string Value);
public sealed record RegisterValuesRequest(Guid SessionId, Guid ProcedureId);
public sealed record RegisterValues(Guid ProcedureId, IReadOnlyList<RegisterValue> Values, IReadOnlyList<string> Registers, long Revision);
public sealed record SetRegisterValuesRequest(Guid SessionId, Guid ProcedureId, IReadOnlyList<RegisterValue> Values, long ExpectedRevision);
public sealed record SegmentInfo(MemoryRegionInfo Region, int ProcedureCount, int GlobalCount, bool GlobalsDeferred = false);
public sealed record SegmentProcedureRequest(Guid SessionId, Guid ProgramId, string SegmentAddress, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record GlobalsRequest(Guid SessionId, Guid ProgramId, string SegmentAddress, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record GlobalInfo(string Address, string Name, string Type, int Size, string Value);
public sealed record GlobalsPage(IReadOnlyList<GlobalInfo> Items, int Total, int? NextOffset, long Revision);
// Addresses, when set, finds what points to any of them, as Forms does for a multiple selection.
public sealed record ReferencesRequest(Guid SessionId, Guid ProgramId, string Address, int Offset = 0, int Count = 100, long? ExpectedRevision = null,
    IReadOnlyList<string>? Addresses = null, SearchView View = SearchView.Default);
public sealed record SymbolsRequest(Guid SessionId, Guid ProgramId, string Path, SymbolProvider? Provider = null);
public sealed record SymbolInfo(string? Address, string? Name, string Type);
public sealed record SymbolList(string Path, string Source, IReadOnlyList<SymbolInfo> Items, int Total);
public sealed record JobRequest(Guid JobId);
public enum ProcedureFilter { All, Roots, Leaves }
public enum ProcedureSort { Address, Name, Segment }
public sealed record ProcedureRequest(Guid SessionId, int Offset = 0, int Count = 200, long? ExpectedRevision = null, string? Filter = null,
    ProcedureFilter BaseFilter = ProcedureFilter.All, ProcedureSort SortBy = ProcedureSort.Address, bool Descending = false);
public sealed record OutputRequest(Guid SessionId, Guid OutputId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);

public sealed record ProgramInfo(Guid Id, string Name, string Architecture);
public sealed record ProgramDetails(Guid Id, string Name, string Architecture, string Platform, string Path,
    string[]? ArchiveFragments = null, string? AssemblerArchitecture = null, string? AssemblerLoadAddress = null);
public sealed record ProjectDetails(Guid SessionId, string InputPath, IReadOnlyList<ProgramDetails> Programs,
    IReadOnlyList<string> MetadataFiles, IReadOnlyList<string> ScriptFiles, long Revision,
    string? ProjectPath = null, string? OutputDirectory = null);
public enum ProjectInputKind { Binary, Metadata, Script }
public sealed record ProjectInputRequest(Guid SessionId, ProjectInputKind Kind, string Path, bool Add, long ExpectedRevision);
// Mirrors the Windows Forms decompiler phases: loaded, scanned, data flow analyzed, and types reconstructed and structured.
public enum AnalysisStage { Initial, Scanned, Analyzed, Completed }
public sealed record RevisionRequest(Guid SessionId, long ExpectedRevision);
public sealed record SessionInfo(Guid Id, string InputPath, IReadOnlyList<ProgramInfo> Programs, Guid? JobId, long Revision = 1,
    AnalysisOptions? AnalysisOptions = null, AnalysisStage AnalysisStage = AnalysisStage.Initial, string? ProjectPath = null,
    bool IsAssembled = false)
{
    public string? OutputDirectory => ProjectPath is null ? null : Path.ChangeExtension(ProjectPath, ".reko");
}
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
public enum DiagnosticKind { Address, Procedure, Block, Statement, JumpTable, File }
public sealed record DiagnosticFrame(string FileName, int LineNumber, string MethodName, string? ProjectPath = null);
public sealed record DiagnosticTarget(DiagnosticKind Kind, Guid? ProgramId = null, string? Address = null,
    string? ProcedureAddress = null, Guid? ProcedureId = null, string? BlockId = null,
    string? Path = null, int? LineNumber = null, IReadOnlyList<DiagnosticFrame>? Frames = null,
    string? Architecture = null, string? Vector = null, int? Stride = null);
public sealed record DiagnosticInfo(string Severity, string Message, string? Location, DiagnosticTarget? Target = null);
public sealed record DiagnosticFilter(bool Errors = true, bool Warnings = true, bool Information = true)
{
    public bool Matches(DiagnosticInfo item) => item.Severity switch
    {
        "error" => Errors,
        "warning" => Warnings,
        _ => Information
    };
}
public sealed record DiagnosticsRequest(Guid SessionId, DiagnosticFilter? Filter = null);
public sealed record DiagnosticReport(IReadOnlyList<DiagnosticInfo> Items, int Omitted,
    IReadOnlyDictionary<string, string> ConsoleOutput);

public enum JobState { Queued, Running, Completed, Failed, Cancelled }

public sealed record JobInfo(
    Guid Id,
    Guid SessionId,
    JobState State,
    string Stage,
    string? Error,
    IReadOnlyList<DiagnosticInfo> Diagnostics,
    int OmittedDiagnostics,
    IReadOnlyDictionary<string, string>? ConsoleOutput = null)
{
    public DiagnosticReport Report() => new(Diagnostics, OmittedDiagnostics, ConsoleOutput ?? new Dictionary<string, string>());
}

public sealed record JobStatus(Guid Id, JobState State, string Stage, string? Error);
public sealed record SessionSnapshot(SessionInfo Session, JobStatus? Job, int ProcedureCount, IReadOnlyList<OutputInfo> Outputs);
public sealed record StateSnapshot(Guid InstanceId, long Sequence, IReadOnlyList<SessionSnapshot> Sessions);
public sealed record ChangeRequest(Guid InstanceId, long AfterSequence, int Count = 200, int WaitMilliseconds = 1000);
public sealed record StateChange(long Sequence, string Kind, Guid SessionId, long Revision);
public sealed record ChangeBatch(Guid InstanceId, long Sequence, IReadOnlyList<StateChange> Changes, bool RequiresSnapshot);
public sealed record HostStateUpdate(StateSnapshot? Snapshot, string? ConnectionError);
public sealed record ProcedureBatchEdit(Guid ProcedureId, string? Name = null, string? Signature = null);
public sealed record EditProceduresRequest(Guid SessionId, ProcedureBatchEdit[] Edits, long ExpectedRevision);
public sealed record ProcedureSourcesRequest(Guid SessionId, Guid[] ProcedureIds, int Count = 4096, long? ExpectedRevision = null);
public sealed record CommentEdit(string Address, string? Text);
public sealed record SetCommentsRequest(Guid SessionId, Guid ProgramId, CommentEdit[] Comments, long ExpectedRevision);
public sealed record DeclarationEdit(string Address, string Text);
public sealed record SetDeclarationsRequest(Guid SessionId, Guid ProgramId, DeclarationEdit[] Declarations, long ExpectedRevision);
public sealed record RenameProcedureRequest(Guid SessionId, Guid ProcedureId, string Name, long ExpectedRevision);
public sealed record EditProcedureSignatureRequest(Guid SessionId, Guid ProcedureId, string Signature, long ExpectedRevision);
public sealed record ProcedureDetailRequest(Guid SessionId, Guid ProcedureId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);
public sealed record ProcedureDetail(ProcedureInfo Procedure, OutputChunk Source);
public sealed record ProgramRequest(Guid SessionId, Guid ProgramId, bool DeferAnalysis = false);
public sealed record AnalysisOptions(bool ExtractResources = false);
public sealed record SetAnalysisOptionsRequest(Guid SessionId, AnalysisOptions Options, long ExpectedRevision);
// Unscanned lists the image-map fragments the scanner did not reach (Forms "Show unscanned fragments"), Strings finds strings
// as the Forms Find strings dialog does, and Procedures lists every procedure (Forms "Find all procedures"); they ignore Query.
public enum SearchMode { Text, Pattern, Unscanned, Strings, Procedures }
// The Forms "View as code/strings/data" renderings of the details column; Default picks the rendering Forms uses for the search.
public enum SearchView { Default, Code, Strings, Data }
public enum StringCharacters { Ascii, Utf16LittleEndian, Utf16BigEndian }
public enum StringLayoutKind { NullTerminated, BytePrefixed, UInt16Prefixed, UInt32Prefixed }
// Areas uses the Forms search-area syntax: segment names and [begin-end] or [begin-end) address ranges separated by commas.
public sealed record StringSearchOptions(StringCharacters Characters = StringCharacters.Ascii,
    StringLayoutKind Layout = StringLayoutKind.NullTerminated, int MinimumLength = 5, string? Areas = null);
public sealed record SearchAreaRequest(Guid SessionId, Guid ProgramId, string Areas);
public sealed record SearchAreaCheck(bool Valid, string? Formatted, string? Error);
public sealed record SearchRequest(Guid SessionId, Guid ProgramId, string Query, int Offset = 0, int Count = 100, long? ExpectedRevision = null,
    SearchMode Mode = SearchMode.Text, StringSearchOptions? Strings = null, SearchView View = SearchView.Default);
// The Forms result columns: Program, Address, Type (image-map data type) and the rendered Preview; Kind ("code", "data" or
// "unknown") selects the row color. ProcedureId is set for procedure results.
public sealed record SearchHit(string Address, string Preview, string? Type = null, string? Kind = null, int Length = 0,
    Guid? ProcedureId = null, string? Program = null);
public sealed record SearchPage(IReadOnlyList<SearchHit> Items, int Total, int? NextOffset, long Revision, SearchView View = SearchView.Default);
public sealed record MarkProceduresRequest(Guid SessionId, Guid ProgramId, IReadOnlyList<string> Addresses, string? Architecture, long ExpectedRevision);
public sealed record MarkTypesRequest(Guid SessionId, Guid ProgramId, IReadOnlyList<string> Addresses, string Type, long ExpectedRevision);
public sealed record MarkStringsRequest(Guid SessionId, Guid ProgramId, IReadOnlyList<string> Addresses, StringSearchOptions Options, long ExpectedRevision);
public sealed record CallHierarchyRequest(Guid SessionId, Guid ProgramId, Guid? ProcedureId = null, string? ExternalName = null,
    int CallerOffset = 0, int CalleeOffset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record CallTarget(Guid? ProcedureId, string Name, string? Address);
public sealed record CallNeighbors(IReadOnlyList<CallTarget> Items, int Total, int? NextOffset);
public sealed record CallHierarchyPage(CallTarget Focus, CallNeighbors Callers, CallNeighbors Callees, long Revision,
    string? Signature = null);
public sealed record CallGraphRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record CallGraphNode(Guid ProcedureId, string Name, string Address);
public sealed record CallGraphEdge(Guid CallerId, Guid CalleeId);
public sealed record CallGraphPage(IReadOnlyList<CallGraphNode> Nodes, IReadOnlyList<CallGraphEdge> Edges, int Total, int? NextOffset, long Revision);
public sealed record ResourceListRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record ResourcePage(IReadOnlyList<ResourceInfo> Items, int Total, int? NextOffset, long Revision);
public sealed record ResourceInfo(Guid Id, Guid ProgramId, string Name, string Path, string? Type, string? FileExtension, int Length);
public sealed record ResourceRequest(Guid SessionId, Guid ProgramId, Guid ResourceId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);
// Kind is "Binary", "Image", "Text", "Table" or "Audio"; Image holds an image file in ImageFormat (.bmp, .ico, .png, .gif, .jpg).
public sealed record ResourceEntry(string Key, string Value);
public sealed record ResourcePreviewInfo(Guid ResourceId, string Kind, string Description, byte[]? Image, string? ImageFormat, string? Text,
    IReadOnlyList<ResourceEntry> Entries, long Revision);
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
public enum ImportSort { Address, Module, Name }
public sealed record ImportListRequest(Guid SessionId, Guid ProgramId, int Offset = 0, int Count = 200, long? ExpectedRevision = null,
    ImportSort SortBy = ImportSort.Address, bool Descending = false);
public sealed record ImportInfo(string Address, string? Module, string Name);
public sealed record ImportPage(IReadOnlyList<ImportInfo> Items, int Total, int? NextOffset, long Revision);
public sealed record DisassemblyRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 100, long? ExpectedRevision = null,
    string? Architecture = null, bool PcRelative = false, bool Canonical = false);
// Kind is "mnemonic", "text", "address" or "procedure"; Target is the referenced address for navigable parts.
public sealed record InstructionPart(string Text, string Kind, string? Target = null);
public sealed record InstructionInfo(string Address, byte[] Bytes, string Text, IReadOnlyList<InstructionPart>? Parts = null,
    string? Label = null, bool IsCall = false, string? Annotation = null, bool IsIndirectJump = false);

public sealed record JumpTableDefinition(string TableAddress, string IndexRegister, int EntrySize, string[] Destinations);
public sealed record JumpTableInfo(string Address, int PointerSize, string[] Registers, JumpTableDefinition? Table, long Revision);
public sealed record PreviewJumpTableRequest(Guid SessionId, Guid ProgramId, string Address, string TableAddress,
    int EntrySize, int Count, string? RelativeBase, long ExpectedRevision);
public sealed record JumpTableEntry(string Address, string Instruction);
public sealed record SetJumpTableRequest(Guid SessionId, Guid ProgramId, string Address, JumpTableDefinition? Table, long ExpectedRevision);
public sealed record DisassemblyPage(IReadOnlyList<InstructionInfo> Items, string? NextAddress, long Revision);
public sealed record FormatCatalog(IReadOnlyList<string> Architectures, IReadOnlyList<string> Platforms,
    IReadOnlyDictionary<string, ProcessorSettings>? ProcessorSettings = null,
    IReadOnlyDictionary<string, AnalysisSetting[]>? PlatformSettings = null);
public sealed record AssemblerCatalog(IReadOnlyList<string> Architectures);

// Styled code shared by all frontends. Style is null (plain), "keyword", "type", "comment", "label", "link", "mnemonic",
// "address", "bytes" or "data". TargetKind is "address", "procedure" or "block" for navigable spans.
public sealed record CodeSpan(string Text, string? Style = null, string? Target = null, string? TargetKind = null, Guid? ProcedureId = null);
// Kind is "code", "data", "unknown", "comment" or "label" in listings and null in decompiled code.
// ProcedureId is the procedure whose code the line belongs to, in the code pane of a code view.
public sealed record CodeLine(IReadOnlyList<CodeSpan> Spans, string? Address = null, string? Kind = null, Guid? ProcedureId = null);
public sealed record CodeText(IReadOnlyList<CodeLine> Lines, int Offset, int Total, int? NextOffset, long Revision);
public sealed record CodeRequest(Guid SessionId, Guid ProcedureId, int Offset = 0, int Count = 1000, long? ExpectedRevision = null);
public sealed record ProcedureCode(ProcedureInfo Procedure, CodeText Code, AnalysisStage Stage);
public sealed record GlobalsCodeRequest(Guid SessionId, Guid ProgramId, string SegmentAddress, int Offset = 0, int Count = 1000,
    long? ExpectedRevision = null);
public sealed record ListingRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 200, long? ExpectedRevision = null);
// ProcedureId is the procedure whose code contains Address, so code views can follow listing navigation.
public sealed record ListingPage(string Address, IReadOnlyList<CodeLine> Lines, string? NextAddress, string? PreviousAddress, long Revision,
    Guid? ProcedureId = null);
public sealed record FlowGraphNode(string Id, string Name, string Address, IReadOnlyList<CodeLine> Lines);
public sealed record FlowGraphEdge(string From, string To);
public sealed record FlowGraph(Guid ProcedureId, IReadOnlyList<FlowGraphNode> Nodes, IReadOnlyList<FlowGraphEdge> Edges, bool Truncated, long Revision);
// Address is the anchor the declaration applies to: a procedure entry or the start of a typed item.
public sealed record DeclarationInfo(string Address, string? Text, bool IsProcedure, string Hint, long Revision);
public sealed record DeclarationRequest(Guid SessionId, Guid ProgramId, string Address, string Text);
// Kind is "Signature", "Name", "Global" or "Invalid".
public sealed record DeclarationCheck(bool Valid, string Kind, string? Name, string? Error);
public sealed record SetDeclarationRequest(Guid SessionId, Guid ProgramId, string Address, string Text, long ExpectedRevision);
public sealed record CommentInfo(string Address, string? Text, long Revision);
public sealed record SetCommentRequest(Guid SessionId, Guid ProgramId, string Address, string? Text, long ExpectedRevision);
public sealed record SetBlockLabelRequest(Guid SessionId, Guid ProcedureId, string BlockId, string? Label, long ExpectedRevision);

// The Windows Forms combined code view as two virtual documents of a whole program: the mixed code/data listing of the
// image map, and the code of every procedure and typed global in address order (only the segment's globals when
// SegmentAddress is set). Frontends page the lines they display and let the host map positions between the panes.
public enum CodePane { Listing, Code }
public sealed record CodeViewRequest(Guid SessionId, Guid ProgramId, string? SegmentAddress = null, long? ExpectedRevision = null);
public sealed record CodeViewInfo(int ListingLines, int CodeLines, AnalysisStage Stage, long Revision);
public sealed record CodeViewLinesRequest(Guid SessionId, Guid ProgramId, CodePane Pane, int Offset = 0, int Count = 200,
    string? SegmentAddress = null, long? ExpectedRevision = null);
public sealed record CodeViewLocateRequest(Guid SessionId, Guid ProgramId, string Address, string? SegmentAddress = null, long? ExpectedRevision = null);
public sealed record CodeViewSyncRequest(Guid SessionId, Guid ProgramId, CodePane Pane, int Line, string? SegmentAddress = null,
    long? ExpectedRevision = null);
// The corresponding lines of both panes; Address is the listing line's address and ProcedureId the procedure shown at CodeLine.
public sealed record CodeViewPosition(int ListingLine, int CodeLine, string? Address, Guid? ProcedureId, string? ProcedureName, long Revision);

public sealed record HostChallenge(Guid Nonce);
public sealed record HostShutdown(Guid InstanceId);
public sealed record HostProof(string Signature)
{
    public static HostProof Sign(byte[] key, Guid nonce, Guid instance, int pid) =>
        new(Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(key,
            System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"Reko/{WireProtocol.Version}/{nonce:N}/{instance:N}/{pid}")))));
}

public sealed record SignatureDirectory(string Path, bool IsDefault);
public sealed record SignatureDirectoryEdit(string Path, string ExpectedPath);
public enum LibraryEdit { AddDirectory, RemoveDirectory, AddFile, RemoveFile, Enable, Disable, EnableDiscovery, DisableDiscovery }
public sealed record LibraryEditRequest(Guid SessionId, long ExpectedRevision, LibraryEdit Action, string? Path = null);
public sealed record LibraryFile(string Path, string? Directory, bool Global, bool Enabled, int? Matches, string? Problem, bool Metadata = false);
public sealed record LibraryCatalog(long Revision, string GlobalDirectory, string ProjectDirectory, string[] ExtraDirectories,
    LibraryFile[] Files, bool DiscoverProcedures, bool NeedsRescan);
