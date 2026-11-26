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

public sealed record HostInfo(int ProtocolVersion, string EngineDirectory);
public sealed record OpenBinaryRequest(string Path);
public sealed record SessionRequest(Guid SessionId);
public sealed record JobRequest(Guid JobId);
public sealed record ProcedureRequest(Guid SessionId, int Offset = 0, int Count = 200);
public sealed record OutputRequest(Guid SessionId, Guid OutputId, int Offset = 0, int Count = WireProtocol.MaximumChunkLength);

public sealed record ProgramInfo(Guid Id, string Name, string Architecture);
public sealed record SessionInfo(Guid Id, string InputPath, IReadOnlyList<ProgramInfo> Programs, Guid? JobId);
public sealed record ProcedureInfo(Guid Id, Guid ProgramId, string Name, string Address);
public sealed record ProcedurePage(IReadOnlyList<ProcedureInfo> Items, int Total, int? NextOffset);
public sealed record OutputInfo(Guid Id, string Name, int Length);
public sealed record OutputChunk(Guid OutputId, string Text, int Offset, int? NextOffset);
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
