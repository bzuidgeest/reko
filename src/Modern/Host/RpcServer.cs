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
    private sealed record Reply(byte[] Identity, RpcResponse Response);
    private readonly string endpoint;
    private readonly byte[] tokenHash;
    private readonly SessionManager sessions;
    private readonly EngineRuntime runtime;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RpcServer(ConnectionOptions connection, SessionManager sessions, EngineRuntime runtime)
    {
        connection.Validate();
        endpoint = connection.Endpoint;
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
            socket.Bind(endpoint);
            replies.ReceiveReady += (_, _) =>
            {
                var reply = replies.Dequeue()
                    ?? throw new InvalidOperationException("The response queue signalled readiness without a response.");
                var message = new NetMQMessage();
                message.Append(reply.Identity);
                message.Append(JsonSerializer.Serialize(reply.Response, WireProtocol.Json));
                if (!socket.TrySendMultipartMessage(TimeSpan.FromMilliseconds(100), message))
                    Console.Error.WriteLine($"Could not deliver response {reply.Response.RequestId}; the client may have disconnected.");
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
        try
        {
            var request = JsonSerializer.Deserialize<RpcRequest>(json, WireProtocol.Json)
                ?? throw new RequestException("InvalidRequest", "The request must be an object.");
            requestId = request.RequestId;
            if (request.AccessToken is null || request.AccessToken.Length > 128
                || !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(request.AccessToken)), tokenHash))
                throw new RequestException("Unauthorized", "The host access token is invalid.");
            if (request.Version != WireProtocol.Version)
                throw new RequestException("UnsupportedVersion", $"This host supports protocol version {WireProtocol.Version}.");
            if (requestId == Guid.Empty)
                throw new RequestException("InvalidRequest", "A nonempty request ID is required.");
            object result = request.Method switch
            {
                "host.info" => new HostInfo(WireProtocol.Version, runtime.DirectoryPath, sessions.InstanceId),
                "host.formats" => await sessions.GetFormatsAsync().WaitAsync(cancellation),
                "state.snapshot" => sessions.GetState(),
                "state.changes" => await sessions.GetChangesAsync(Read<ChangeRequest>(request), cancellation),
                "sessions.list" => sessions.ListSessions(),
                "sessions.open" => await sessions.OpenAsync(Read<OpenBinaryRequest>(request)).WaitAsync(cancellation),
                "sessions.get" => sessions.GetSession(Read<SessionRequest>(request).SessionId),
                "jobs.start" => sessions.Start(Read<SessionRequest>(request).SessionId),
                "jobs.get" => sessions.GetJob(Read<JobRequest>(request).JobId),
                "jobs.cancel" => sessions.Cancel(Read<JobRequest>(request).JobId),
                "procedures.list" => sessions.GetProcedures(Read<ProcedureRequest>(request)),
                "procedures.get" => await sessions.GetProcedureAsync(Read<ProcedureDetailRequest>(request)).WaitAsync(cancellation),
                "procedures.rename" => await sessions.RenameProcedureAsync(Read<RenameProcedureRequest>(request)).WaitAsync(cancellation),
                "memory.map" => await sessions.GetMemoryMapAsync(Read<ProgramRequest>(request)).WaitAsync(cancellation),
                "memory.read" => await sessions.ReadMemoryAsync(Read<MemoryRequest>(request)).WaitAsync(cancellation),
                "disassembly.read" => await sessions.GetDisassemblyAsync(Read<DisassemblyRequest>(request)).WaitAsync(cancellation),
                "outputs.list" => sessions.ListOutputs(Read<SessionRequest>(request).SessionId),
                "outputs.read" => sessions.GetOutput(Read<OutputRequest>(request)),
                _ => throw new RequestException("UnknownMethod", "The requested method is not supported.")
            };
            response = new(WireProtocol.Version, requestId, JsonSerializer.SerializeToElement(result, WireProtocol.Json), null);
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
        replies.Enqueue(new(identity, response));
    }

    private static RpcResponse Failure(Guid id, string code, string message) => new(WireProtocol.Version, id, null, new(code, message));
    private static T Read<T>(RpcRequest request)
    {
        if (request.Parameters.ValueKind != JsonValueKind.Object)
            throw new RequestException("InvalidRequest", "Request parameters must be an object.");
        return request.Parameters.Deserialize<T>(WireProtocol.Json)
            ?? throw new RequestException("InvalidRequest", "Request parameters must not be null.");
    }
}
