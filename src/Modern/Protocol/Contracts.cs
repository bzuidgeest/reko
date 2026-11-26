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

public sealed record HostInfo(int ProtocolVersion, string EngineDirectory, Guid InstanceId);
public sealed record RawImageOptions(string Architecture, string Platform, string LoadAddress, string EntryPoint);
public sealed record OpenBinaryRequest(string Path, RawImageOptions? Raw = null);
public sealed record SessionRequest(Guid SessionId);
public sealed record JobRequest(Guid JobId);
public sealed record ProcedureRequest(Guid SessionId, int Offset = 0, int Count = 200, long? ExpectedRevision = null);
public sealed record OutputRequest(Guid SessionId, Guid OutputId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);

public sealed record ProgramInfo(Guid Id, string Name, string Architecture);
public sealed record SessionInfo(Guid Id, string InputPath, IReadOnlyList<ProgramInfo> Programs, Guid? JobId, long Revision = 1);
public sealed record ProcedureInfo(Guid Id, Guid ProgramId, string Name, string Address);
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
public sealed record ProcedureDetailRequest(Guid SessionId, Guid ProcedureId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength, long? ExpectedRevision = null);
public sealed record ProcedureDetail(ProcedureInfo Procedure, OutputChunk Source);
public sealed record ProgramRequest(Guid SessionId, Guid ProgramId);
public sealed record MemoryRegionInfo(string Name, string Address, long Length, string Access, int UnitBits);
public sealed record MemoryRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 256, long? ExpectedRevision = null);
public sealed record MemoryChunk(string Address, byte[] Bytes, string? NextAddress, long Revision);
public sealed record DisassemblyRequest(Guid SessionId, Guid ProgramId, string Address, int Count = 100, long? ExpectedRevision = null);
public sealed record InstructionInfo(string Address, byte[] Bytes, string Text);
public sealed record DisassemblyPage(IReadOnlyList<InstructionInfo> Items, string? NextAddress, long Revision);
public sealed record FormatCatalog(IReadOnlyList<string> Architectures, IReadOnlyList<string> Platforms);
