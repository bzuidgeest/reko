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
    private readonly ConnectionOptions connection;
    private readonly TimeSpan timeout;

    public HostClient(ConnectionOptions connection, TimeSpan? timeout = null)
    {
        connection.Validate();
        this.connection = connection;
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (this.timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public Task<HostInfo> GetHostInfoAsync(CancellationToken token = default) =>
        CallAsync<HostInfo>("host.info", new { }, token);
    public Task<FormatCatalog> GetFormatsAsync(CancellationToken token = default) =>
        CallAsync<FormatCatalog>("host.formats", new { }, token);
    public Task<StateSnapshot> GetStateAsync(CancellationToken token = default) =>
        CallAsync<StateSnapshot>("state.snapshot", new { }, token);
    public Task<ChangeBatch> GetChangesAsync(ChangeRequest request, CancellationToken token = default) =>
        CallAsync<ChangeBatch>("state.changes", request, token);
    public Task<SessionInfo> OpenRawAsync(string path, RawImageOptions options, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.open", new OpenBinaryRequest(path, options), token);
    public Task<SessionInfo> RenameProcedureAsync(RenameProcedureRequest request, CancellationToken token = default) =>
        CallAsync<SessionInfo>("procedures.rename", request, token);
    public Task<ProcedureDetail> GetProcedureAsync(ProcedureDetailRequest request, CancellationToken token = default) =>
        CallAsync<ProcedureDetail>("procedures.get", request, token);
    public Task<MemoryRegionInfo[]> GetMemoryMapAsync(Guid sessionId, Guid programId, CancellationToken token = default) =>
        CallAsync<MemoryRegionInfo[]>("memory.map", new ProgramRequest(sessionId, programId), token);
    public Task<MemoryChunk> ReadMemoryAsync(MemoryRequest request, CancellationToken token = default) =>
        CallAsync<MemoryChunk>("memory.read", request, token);
    public Task<DisassemblyPage> GetDisassemblyAsync(DisassemblyRequest request, CancellationToken token = default) =>
        CallAsync<DisassemblyPage>("disassembly.read", request, token);
    public Task<SessionInfo[]> ListSessionsAsync(CancellationToken token = default) =>
        CallAsync<SessionInfo[]>("sessions.list", new { }, token);
    public Task<SessionInfo> OpenBinaryAsync(string path, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.open", new OpenBinaryRequest(path), token);
    public Task<SessionInfo> GetSessionAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<SessionInfo>("sessions.get", new SessionRequest(sessionId), token);
    public Task<JobInfo> DecompileAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.start", new SessionRequest(sessionId), token);
    public Task<JobInfo> GetJobAsync(Guid jobId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.get", new JobRequest(jobId), token);
    public Task<JobInfo> CancelJobAsync(Guid jobId, CancellationToken token = default) =>
        CallAsync<JobInfo>("jobs.cancel", new JobRequest(jobId), token);
    public Task<ProcedurePage> GetProceduresAsync(Guid sessionId, int offset = 0, int count = 200, CancellationToken token = default) =>
        CallAsync<ProcedurePage>("procedures.list", new ProcedureRequest(sessionId, offset, count), token);
    public Task<OutputInfo[]> ListOutputsAsync(Guid sessionId, CancellationToken token = default) =>
        CallAsync<OutputInfo[]>("outputs.list", new SessionRequest(sessionId), token);
    public Task<OutputChunk> GetOutputAsync(Guid sessionId, Guid outputId, int offset = 0,
        int count = WireProtocol.MaximumChunkLength, CancellationToken token = default) =>
        CallAsync<OutputChunk>("outputs.read", new OutputRequest(sessionId, outputId, offset, count), token);

    public async IAsyncEnumerable<HostStateUpdate> WatchStateAsync(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        StateSnapshot? state = null;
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
                || exception is HostException { Code: "HostStopping" })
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
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var request = new RpcRequest(WireProtocol.Version, Guid.NewGuid(), connection.AccessToken,
                method, JsonSerializer.SerializeToElement(parameters, WireProtocol.Json));
            using var socket = new DealerSocket();
            socket.Options.Linger = TimeSpan.Zero;
            socket.Connect(connection.Endpoint);
            if (!socket.TrySendFrame(timeout, JsonSerializer.Serialize(request, WireProtocol.Json)))
                throw new TimeoutException("The host request could not be sent.");

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < timeout)
            {
                token.ThrowIfCancellationRequested();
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
