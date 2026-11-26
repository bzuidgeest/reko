using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NetMQ;
using NetMQ.Sockets;
using NUnit.Framework;
using Reko.Modern.Avalonia;
using Reko.Modern.Client;
using Reko.Modern.Host;
using Reko.Modern.Protocol;

[assembly: AvaloniaTestApplication(typeof(Reko.Modern.Tests.HeadlessApplication))]

namespace Reko.Modern.Tests;

public static class HeadlessApplication
{
    public static global::Avalonia.AppBuilder BuildAvaloniaApp() =>
        global::Avalonia.AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

[TestFixture, NonParallelizable]
public sealed class HostWorkflowTests
{
    private readonly CancellationTokenSource stop = new();
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"reko-modern-test-{Guid.NewGuid():N}");
    private EngineRuntime? runtime;
    private SessionManager? sessions;
    private Task? serving;
    private HostClient client = null!;
    private ConnectionOptions connection = null!;
    private string binary = null!;

    [OneTimeSetUp]
    public async Task StartHost()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var engine = Environment.GetEnvironmentVariable("REKO_ENGINE_DIRECTORY")
            ?? Path.Combine(root, "src/Drivers/CmdLine/bin/x64/Release/net10.0");
        runtime = new EngineRuntime(engine);
        Directory.CreateDirectory(directory);
        binary = Path.Combine(directory, "return42.elf");
        WriteElf(binary);
        connection = new(CreateEndpoint(), Guid.NewGuid().ToString("N"));
        sessions = new SessionManager(runtime, Path.Combine(directory, "output"));
        var server = new RpcServer(connection, sessions, runtime);
        serving = server.RunAsync(stop.Token);
        await server.Ready.WaitAsync(TimeSpan.FromSeconds(10));
        client = new HostClient(connection, TimeSpan.FromSeconds(10));
    }

    [OneTimeTearDown]
    public async Task StopHost()
    {
        stop.Cancel();
        if (serving is not null)
            await serving;
        if (sessions is not null)
            await sessions.DisposeAsync();
        runtime?.Dispose();
        stop.Dispose();
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    [Test]
    public void RejectsInvalidInputsAndCredentials()
    {
        var missing = Assert.ThrowsAsync<HostException>(() => client.OpenBinaryAsync(Path.Combine(directory, "missing")));
        Assert.That(missing!.Code, Is.EqualTo("InvalidPath"));
        var unknown = Assert.ThrowsAsync<HostException>(() => client.GetSessionAsync(Guid.NewGuid()));
        Assert.That(unknown!.Code, Is.EqualTo("UnknownSession"));
        var unauthorized = new HostClient(connection with { AccessToken = "invalid" });
        var denied = Assert.ThrowsAsync<HostException>(() => unauthorized.GetHostInfoAsync());
        Assert.That(denied!.Code, Is.EqualTo("Unauthorized"));
        var method = Assert.ThrowsAsync<HostException>(() => client.CallAsync<HostInfo>("not.a.method", new { }));
        Assert.That(method!.Code, Is.EqualTo("UnknownMethod"));
    }

    [TestCase(999, false, "UnsupportedVersion")]
    [TestCase(1, true, "InvalidRequest")]
    public async Task RejectsInvalidWireRequests(int version, bool omitParameters, string expectedCode)
    {
        var request = new RpcRequest(version, Guid.NewGuid(), connection.AccessToken, "host.info",
            JsonSerializer.SerializeToElement(new { }));
        var wire = omitParameters
            ? JsonSerializer.Serialize(new { request.Version, request.RequestId, request.AccessToken, Method = "sessions.open" }, WireProtocol.Json)
            : JsonSerializer.Serialize(request, WireProtocol.Json);
        var response = await Task.Run(() =>
        {
            using var socket = new DealerSocket();
            socket.Options.Linger = TimeSpan.Zero;
            socket.Connect(connection.Endpoint);
            socket.SendFrame(wire);
            Assert.That(socket.TryReceiveFrameString(TimeSpan.FromSeconds(5), out var json), Is.True);
            ArgumentNullException.ThrowIfNull(json);
            return JsonSerializer.Deserialize<RpcResponse>(json, WireProtocol.Json)!;
        });
        Assert.That(response.RequestId, Is.EqualTo(request.RequestId));
        Assert.That(response.Error?.Code, Is.EqualTo(expectedCode));
    }

    [Test]
    public async Task TwoClientsShareRealDecompilationAndPagedOutput()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = await client.OpenBinaryAsync(binary, timeout.Token);
        var second = new HostClient(connection);
        Assert.That((await second.GetSessionAsync(session.Id, timeout.Token)).InputPath, Is.EqualTo(binary));
        var early = Assert.ThrowsAsync<HostException>(() => second.GetProceduresAsync(session.Id));
        Assert.That(early!.Code, Is.EqualTo("NotReady"));
        var job = await client.DecompileAsync(session.Id, timeout.Token);
        var completed = await second.WaitForJobAsync(job.Id, timeout.Token);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        Assert.That((await client.CancelJobAsync(job.Id, timeout.Token)).State, Is.EqualTo(JobState.Completed));
        var repeat = Assert.ThrowsAsync<HostException>(() => client.DecompileAsync(session.Id));
        Assert.That(repeat!.Code, Is.EqualTo("AlreadyStarted"));
        var page = await second.GetProceduresAsync(session.Id, count: 1, token: timeout.Token);
        Assert.That(page.Total, Is.GreaterThan(0));
        Assert.That(page.Items, Has.Count.EqualTo(1));
        var outputs = await second.ListOutputsAsync(session.Id, timeout.Token);
        var source = outputs.First(output => output.Name.EndsWith(".c", StringComparison.Ordinal));
        var text = new StringBuilder();
        int? offset = 0;
        while (offset is { } current)
        {
            var chunk = await second.GetOutputAsync(session.Id, source.Id, current, 17, timeout.Token);
            Assert.That(chunk.Text.Length, Is.LessThanOrEqualTo(17));
            text.Append(chunk.Text);
            offset = chunk.NextOffset;
        }
        Assert.That(text.ToString(), Does.Contain("return"));
        Assert.That(text.ToString(), Does.Match("(?i)(0x2a|42)"));
        var range = Assert.ThrowsAsync<HostException>(() => client.GetOutputAsync(session.Id, source.Id, -1));
        Assert.That(range!.Code, Is.EqualTo("InvalidRange"));
        Assert.That(Directory.GetFiles(directory, "*.c"), Is.Empty, "Output must not be written beside the input binary.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task McpAdapterExposesTheHostWorkflowOverStdio(bool launchThroughHost)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        var host = Path.GetFullPath($"../../../../Host/bin/{configuration}/net10.0/Reko.Modern.Host.dll",
            TestContext.CurrentContext.TestDirectory);
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Reko integration test",
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = launchThroughHost
                ? [host, "--engine-directory", runtime!.DirectoryPath,
                    "--output-directory", Path.Combine(directory, "launched-host"), "--frontend", "mcp"]
                : [typeof(Mcp.DecompilerTools).Assembly.Location],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["REKO_HOST_ENDPOINT"] = launchThroughHost ? CreateEndpoint() : connection.Endpoint,
                ["REKO_HOST_TOKEN"] = launchThroughHost ? null : connection.AccessToken
            }
        });
        await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var tools = await mcp.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.That(tools.Select(tool => tool.Name), Does.Contain("reko_open_binary"));
        var session = await Invoke<SessionInfo>("reko_open_binary", new Dictionary<string, object?> { ["path"] = binary });
        var job = await Invoke<JobInfo>("reko_decompile", new Dictionary<string, object?> { ["sessionId"] = session.Id });
        while (job.State is JobState.Queued or JobState.Running)
        {
            await Task.Delay(100, timeout.Token);
            job = await Invoke<JobInfo>("reko_get_job", new Dictionary<string, object?> { ["jobId"] = job.Id });
        }
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var outputs = await Invoke<OutputInfo[]>("reko_list_outputs", new Dictionary<string, object?> { ["sessionId"] = session.Id });
        var source = outputs.First(output => output.Name.EndsWith(".c", StringComparison.Ordinal));
        var chunk = await Invoke<OutputChunk>("reko_read_output", new Dictionary<string, object?>
        {
            ["sessionId"] = session.Id,
            ["outputId"] = source.Id
        });
        Assert.That(chunk.Text, Does.Contain("return"));
        var state = await Invoke<StateSnapshot>("reko_get_state", []);
        var revision = state.Sessions.Single(item => item.Session.Id == session.Id).Session.Revision;
        var procedures = await Invoke<ProcedurePage>("reko_list_procedures", new() { ["sessionId"] = session.Id });
        var procedure = procedures.Items.First();
        var renamed = await Invoke<SessionInfo>("reko_rename_procedure", new()
        {
            ["sessionId"] = session.Id,
            ["procedureId"] = procedure.Id,
            ["name"] = "mcp_answer",
            ["expectedRevision"] = revision
        });
        var detail = await Invoke<ProcedureDetail>("reko_get_procedure", new()
        {
            ["sessionId"] = session.Id,
            ["procedureId"] = procedure.Id,
            ["expectedRevision"] = renamed.Revision
        });
        Assert.That(detail.Source.Text, Does.Contain("mcp_answer"));
        var memory = await Invoke<MemoryChunk>("reko_read_memory", new()
        {
            ["sessionId"] = session.Id,
            ["programId"] = procedure.ProgramId,
            ["address"] = procedure.Address,
            ["count"] = 6
        });
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xB8, 42, 0, 0, 0, 0xC3 }));

        async Task<T> Invoke<T>(string name, Dictionary<string, object?> arguments)
        {
            var result = await mcp.CallToolAsync(name, arguments, cancellationToken: timeout.Token);
            Assert.That(result.IsError, Is.Not.True, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
            return JsonSerializer.Deserialize<T>(result.Content.OfType<TextContentBlock>().Single().Text, WireProtocol.Json)!;
        }
    }

    [Test]
    public async Task OutputPagingPreservesUnicodeCharacters()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var path = Path.Combine(directory, "unicode-\U0001F642.elf");
        File.Copy(binary, path);
        var session = await client.OpenBinaryAsync(path, timeout.Token);
        var job = await client.DecompileAsync(session.Id, timeout.Token);
        var completed = await client.WaitForJobAsync(job.Id, timeout.Token);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        var outputs = await client.ListOutputsAsync(session.Id, timeout.Token);
        var source = outputs.First(output => output.Name.EndsWith(".c", StringComparison.Ordinal));
        var full = await client.GetOutputAsync(session.Id, source.Id, token: timeout.Token);
        var position = full.Text.IndexOf("\U0001F642", StringComparison.Ordinal);
        Assert.That(position, Is.GreaterThan(0), "The real output must include the Unicode input filename.");
        var before = await client.GetOutputAsync(session.Id, source.Id, position - 1, 2, timeout.Token);
        Assert.That(before.Text, Is.EqualTo(full.Text.Substring(position - 1, 1)));
        Assert.That(before.NextOffset, Is.EqualTo(position));
        var character = await client.GetOutputAsync(session.Id, source.Id, position, 2, timeout.Token);
        Assert.That(character.Text, Is.EqualTo("\U0001F642"));
        var tooSmall = Assert.ThrowsAsync<HostException>(() => client.GetOutputAsync(session.Id, source.Id, position, 1));
        Assert.That(tooSmall!.Code, Is.EqualTo("InvalidRange"));
        var middle = Assert.ThrowsAsync<HostException>(() => client.GetOutputAsync(session.Id, source.Id, position + 1, 2));
        Assert.That(middle!.Code, Is.EqualTo("InvalidRange"));
    }

    [Test]
    public async Task RevisionedEditsReplayAndRejectStaleReaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var before = await client.GetStateAsync(timeout.Token);
        var session = await client.OpenBinaryAsync(binary, timeout.Token);
        var job = await client.DecompileAsync(session.Id, timeout.Token);
        Assert.That((await client.WaitForJobAsync(job.Id, timeout.Token)).State, Is.EqualTo(JobState.Completed));
        session = await client.GetSessionAsync(session.Id, timeout.Token);
        var procedure = (await client.GetProceduresAsync(session.Id, token: timeout.Token)).Items.First();
        var second = new HostClient(connection);
        var invalid = Assert.ThrowsAsync<HostException>(() => second.RenameProcedureAsync(new(session.Id, procedure.Id, "return", session.Revision)));
        Assert.That(invalid!.Code, Is.EqualTo("InvalidName"));
        var renamed = await client.RenameProcedureAsync(new(session.Id, procedure.Id, "answer", session.Revision), timeout.Token);
        Assert.That(renamed.Revision, Is.EqualTo(session.Revision + 1));
        var stale = Assert.ThrowsAsync<HostException>(() => second.RenameProcedureAsync(new(session.Id, procedure.Id, "other_answer", session.Revision)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
        var stalePage = Assert.ThrowsAsync<HostException>(() => second.GetProcedureAsync(new(session.Id, procedure.Id, ExpectedRevision: session.Revision)));
        Assert.That(stalePage!.Code, Is.EqualTo("StaleRevision"));
        var detail = await second.GetProcedureAsync(new(session.Id, procedure.Id, ExpectedRevision: renamed.Revision), timeout.Token);
        Assert.That(detail.Procedure.Id, Is.EqualTo(procedure.Id));
        Assert.That(detail.Procedure.Name, Is.EqualTo("answer"));
        Assert.That(detail.Source.Text, Does.Contain("answer").And.Contain("return"));
        var changes = await second.GetChangesAsync(new(before.InstanceId, before.Sequence, WaitMilliseconds: 0), timeout.Token);
        Assert.That(changes.RequiresSnapshot, Is.False);
        Assert.That(changes.Changes.Select(change => change.Kind), Does.Contain("SessionOpened").And.Contain("ProcedureRenamed"));
        Assert.That(changes.Changes.Select(change => change.Sequence), Is.Ordered.Ascending);
    }

    [Test]
    public async Task ExpiredChangeCursorRequiresAnAtomicSnapshot()
    {
        var session = await client.OpenBinaryAsync(binary);
        var job = await client.DecompileAsync(session.Id);
        Assert.That((await client.WaitForJobAsync(job.Id)).State, Is.EqualTo(JobState.Completed));
        var procedure = (await client.GetProceduresAsync(session.Id)).Items.First();
        var cursor = await client.GetStateAsync();
        session = await client.GetSessionAsync(session.Id);
        for (var i = 0; i < 1025; ++i)
        {
            session = await sessions!.RenameProcedureAsync(new(session.Id, procedure.Id, $"replay_{i}", session.Revision));
            if (i == 1023)
                Assert.That((await client.GetChangesAsync(new(cursor.InstanceId, cursor.Sequence, WaitMilliseconds: 0))).RequiresSnapshot, Is.False);
        }
        var batch = await client.GetChangesAsync(new(cursor.InstanceId, cursor.Sequence, WaitMilliseconds: 0));
        Assert.That(batch.RequiresSnapshot, Is.True);
        Assert.That(batch.Changes, Is.Empty);
        var snapshot = await client.GetStateAsync();
        Assert.That(snapshot.Sessions.Single(item => item.Session.Id == session.Id).Session.Revision, Is.EqualTo(session.Revision));
        Assert.That(snapshot.Sequence, Is.GreaterThan(cursor.Sequence + 1024));
        var current = await client.GetChangesAsync(new(snapshot.InstanceId, snapshot.Sequence, WaitMilliseconds: 0));
        Assert.That(current.RequiresSnapshot, Is.False);
        Assert.That(current.Changes, Is.Empty);
    }

    [TestCase("x86-protected-32")]
    [TestCase("x86-protected-64")]
    public async Task RawImagesAndMultiProgramProjectsExposePagedAnalysis(string architecture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rawPath = Path.Combine(directory, "return42.raw");
        File.WriteAllBytes(rawPath, [0xB8, 42, 0, 0, 0, 0xC3]);
        var catalog = await client.GetFormatsAsync(timeout.Token);
        Assert.That(catalog.Architectures, Does.Contain("x86-protected-64"));
        Assert.That(catalog.Platforms, Does.Contain("elf-neutral"));
        var outside = Assert.ThrowsAsync<HostException>(() => client.OpenRawAsync(rawPath,
            new(architecture, "elf-neutral", "00400000", "00500000")));
        Assert.That(outside!.Code, Is.EqualTo("InvalidRawOptions"));
        var raw = await client.OpenRawAsync(rawPath, new(architecture, "elf-neutral", "00400000", "00400000"), timeout.Token);
        var program = raw.Programs.Single();
        var memory = await client.ReadMemoryAsync(new(raw.Id, program.Id, "00400000", 2), timeout.Token);
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xB8, 42 }));
        Assert.That(memory.NextAddress, Is.Not.Null);
        var instructions = await client.GetDisassemblyAsync(new(raw.Id, program.Id, "00400000", 1), timeout.Token);
        Assert.That(instructions.Items, Has.Count.EqualTo(1));
        Assert.That(instructions.Items[0].Text, Does.Contain("mov"));
        var next = await client.GetDisassemblyAsync(new(raw.Id, program.Id, instructions.NextAddress!, 1), timeout.Token);
        Assert.That(next.Items[0].Text, Does.Contain("ret"));
        Assert.That(next.NextAddress, Is.Null);
        var map = await client.GetMemoryMapAsync(raw.Id, program.Id, timeout.Token);
        Assert.That(map.Single().Length, Is.EqualTo(6));
        var oversized = Assert.ThrowsAsync<HostException>(() => client.ReadMemoryAsync(new(raw.Id, program.Id, "00400000", 4097)));
        Assert.That(oversized!.Code, Is.EqualTo("InvalidRange"));
        var unmapped = Assert.ThrowsAsync<HostException>(() => client.ReadMemoryAsync(new(raw.Id, program.Id, "12345678")));
        Assert.That(unmapped!.Code, Is.EqualTo("InvalidAddress"));
        var rawJob = await client.DecompileAsync(raw.Id, timeout.Token);
        var completedRaw = await client.WaitForJobAsync(rawJob.Id, timeout.Token);
        Assert.That(completedRaw.State, Is.EqualTo(JobState.Completed), completedRaw.Error);
        var projectPath = Path.Combine(directory, "two-programs.dcproject");
        File.Copy(binary, Path.Combine(directory, "second.elf"), overwrite: true);
        File.WriteAllText(projectPath, """
            <?xml version="1.0" encoding="utf-8"?>
            <project xmlns="http://schemata.jklnet.org/Reko/v5">
              <input><filename>return42.elf</filename></input>
              <input><filename>second.elf</filename></input>
            </project>
            """);
        var project = await client.OpenBinaryAsync(projectPath, timeout.Token);
        Assert.That(project.Programs, Has.Count.EqualTo(2));
        var projectJob = await client.DecompileAsync(project.Id, timeout.Token);
        var completedProject = await client.WaitForJobAsync(projectJob.Id, timeout.Token);
        Assert.That(completedProject.State, Is.EqualTo(JobState.Completed), completedProject.Error);
        var outputs = await client.ListOutputsAsync(project.Id, timeout.Token);
        Assert.That(outputs.Where(output => output.Name.EndsWith(".c")).Select(output => output.ProgramId).Distinct().Count(), Is.EqualTo(2));
        Assert.That(Directory.GetFiles(directory, "*.c"), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PersistedSessionsRestoreEditsAndGuardReferencedInputs(bool changeInput)
    {
        var store = Path.Combine(directory, $"persistent-{Guid.NewGuid():N}");
        var input = Path.Combine(directory, $"persistent-{Guid.NewGuid():N}.elf");
        File.Copy(binary, input);
        SessionInfo session;
        ProcedureInfo procedure;
        OutputInfo output;
        StateSnapshot oldState;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(input);
            var job = first.Start(session.Id);
            while (first.GetJob(job.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
            Assert.That(first.GetJob(job.Id).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            procedure = first.GetProcedures(new(session.Id)).Items.First();
            session = await first.RenameProcedureAsync(new(session.Id, procedure.Id, "persisted_answer", session.Revision));
            output = first.ListOutputs(session.Id).First(item => item.Name.EndsWith(".c"));
            oldState = first.GetState();
        }
        if (changeInput) File.WriteAllBytes(input, [0]);
        await using var second = new SessionManager(runtime!, store);
        Assert.That(second.GetSession(session.Id), Is.EqualTo(session).Using<SessionInfo>((left, right) =>
            left.Id == right.Id && left.Revision == right.Revision));
        Assert.That(second.GetOutput(new(session.Id, output.Id)).Text, Does.Contain("persisted_answer"));
        var changes = await second.GetChangesAsync(new(oldState.InstanceId, oldState.Sequence, WaitMilliseconds: 0), CancellationToken.None);
        Assert.That(changes.RequiresSnapshot, Is.True);
        if (changeInput)
        {
            var changed = Assert.ThrowsAsync<RequestException>(() => second.GetProcedureAsync(new(session.Id, procedure.Id)));
            Assert.That(changed!.Code, Is.EqualTo("InputChanged"));
        }
        else
        {
            var restored = await second.GetProcedureAsync(new(session.Id, procedure.Id));
            Assert.That(restored.Procedure.Id, Is.EqualTo(procedure.Id));
            Assert.That(restored.Source.Text, Does.Contain("persisted_answer"));
        }
    }

    [TestCase(JobState.Queued)]
    [TestCase(JobState.Running)]
    public async Task InterruptedJobsRecoverOnceAndShutdownDoesNotPersistNewJobs(JobState interruptedState)
    {
        var store = Path.Combine(directory, $"interrupted-{Guid.NewGuid():N}");
        var first = new SessionManager(runtime!, store);
        SessionInfo session;
        await using (first)
            session = await first.OpenAsync(binary);
        var stopped = Assert.Throws<RequestException>(() => first.Start(session.Id));
        Assert.That(stopped!.Code, Is.EqualTo("HostStopping"));
        var path = Path.Combine(store, session.Id.ToString("N"), "session.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.That(manifest["job"], Is.Null);

        var jobId = Guid.NewGuid();
        manifest["info"]!["jobId"] = JsonValue.Create(jobId);
        manifest["job"] = JsonSerializer.SerializeToNode(
            new JobInfo(jobId, session.Id, interruptedState, "Analyzing", null, [], 0), WireProtocol.Json);
        File.WriteAllText(path, manifest.ToJsonString(WireProtocol.Json));
        await using (var second = new SessionManager(runtime!, store))
        {
            var job = second.GetJob(jobId);
            Assert.That(job.State, Is.EqualTo(JobState.Failed));
            Assert.That(job.Stage, Is.EqualTo("Interrupted"));
            Assert.That(job.Error, Does.Contain("host stopped"));
            Assert.That(second.GetSession(session.Id).Revision, Is.EqualTo(session.Revision + 1));
        }
        await using var third = new SessionManager(runtime!, store);
        Assert.That(third.GetJob(jobId).State, Is.EqualTo(JobState.Failed));
        Assert.That(third.GetSession(session.Id).Revision, Is.EqualTo(session.Revision + 1));
    }

    [Test]
    public async Task StateWatcherReconnectsAndResynchronizesAfterRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var firstStop = new CancellationTokenSource();
        using var secondStop = new CancellationTokenSource();
        var store = Path.Combine(directory, $"reconnect-{Guid.NewGuid():N}");
        var options = new ConnectionOptions(CreateEndpoint(), "reconnect-test-token");
        var reconnecting = new HostClient(options, TimeSpan.FromSeconds(1));
        SessionManager? first = new(runtime!, store);
        SessionManager? second = null;
        Task? firstServing = null;
        Task? secondServing = null;
        try
        {
            var firstServer = new RpcServer(options, first, runtime!);
            firstServing = firstServer.RunAsync(firstStop.Token);
            await firstServer.Ready.WaitAsync(timeout.Token);
            await using var watcher = reconnecting.WatchStateAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
            Assert.That(await watcher.MoveNextAsync(), Is.True);
            var oldInstance = watcher.Current.Snapshot!.InstanceId;
            var session = await reconnecting.OpenBinaryAsync(binary, timeout.Token);
            Assert.That(await watcher.MoveNextAsync(), Is.True);
            Assert.That(watcher.Current.Snapshot!.Sessions.Select(item => item.Session.Id), Does.Contain(session.Id));
            firstStop.Cancel();
            await firstServing;
            await first.DisposeAsync();
            first = null;
            Assert.That(await watcher.MoveNextAsync(), Is.True);
            Assert.That(watcher.Current.ConnectionError, Is.Not.Null);
            second = new SessionManager(runtime!, store);
            var secondServer = new RpcServer(options, second, runtime!);
            secondServing = secondServer.RunAsync(secondStop.Token);
            await secondServer.Ready.WaitAsync(timeout.Token);
            Assert.That(await watcher.MoveNextAsync(), Is.True);
            Assert.That(watcher.Current.ConnectionError, Is.Null);
            Assert.That(watcher.Current.Snapshot!.InstanceId, Is.Not.EqualTo(oldInstance));
            Assert.That(watcher.Current.Snapshot.Sessions.Select(item => item.Session.Id), Does.Contain(session.Id));
        }
        finally
        {
            firstStop.Cancel();
            secondStop.Cancel();
            if (firstServing is not null) await firstServing;
            if (secondServing is not null) await secondServing;
            if (first is not null) await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
        }
    }

    [Test]
    public async Task StoreRejectsConcurrentOwnersAndCorruptManifests()
    {
        var store = Path.Combine(directory, $"lease-{Guid.NewGuid():N}");
        await using (var first = new SessionManager(runtime!, store))
            Assert.Throws<IOException>(() => new SessionManager(runtime!, store));
        var folder = Path.Combine(store, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manifest = Path.Combine(folder, "session.json");
        File.WriteAllText(manifest, "not JSON");
        Assert.Throws<JsonException>(() => new SessionManager(runtime!, store));
        File.Delete(manifest);
        await using var recovered = new SessionManager(runtime!, store);
        Assert.That(recovered.ListSessions(), Is.Empty);
    }
    private static string CreateEndpoint()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint) listener.LocalEndpoint).Port;
        listener.Stop();
        return $"tcp://127.0.0.1:{port}";
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HostHonorsFrontendExitAndKeepAlivePolicy(bool keepAlive)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        var host = Path.GetFullPath($"../../../../Host/bin/{configuration}/net10.0/Reko.Modern.Host.dll",
            TestContext.CurrentContext.TestDirectory);
        var options = new ConnectionOptions(CreateEndpoint(), "lifecycle-test-token");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { host, "--engine-directory", runtime!.DirectoryPath, "--output-directory",
            Path.Combine(directory, $"lifecycle-{Guid.NewGuid():N}"), "--endpoint", options.Endpoint, "--frontend", "mcp" })
            start.ArgumentList.Add(argument);
        if (keepAlive) start.ArgumentList.Add("--keep-alive");
        start.Environment["REKO_HOST_TOKEN"] = options.AccessToken;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The host did not start.");
        var frontendExit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
                if (line.StartsWith("Reko frontend exited", StringComparison.Ordinal)) frontendExit.TrySetResult(line);
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        try
        {
            process.StandardInput.Close();
            Assert.That(await frontendExit.Task.WaitAsync(timeout.Token), Does.Contain("code 0"));
            if (keepAlive)
            {
                Assert.That(process.HasExited, Is.False);
                var info = await new HostClient(options).GetHostInfoAsync(timeout.Token);
                Assert.That(info.ProtocolVersion, Is.EqualTo(WireProtocol.Version));
            }
            else
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.That(process.ExitCode, Is.EqualTo(0));
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stderr, stdout);
        }
    }

    [AvaloniaTest]
    public async Task DockedFrontendDisplaysRealHostOutput()
    {
        var window = new MainWindow();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary));
        window.DataContext = model;
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            await model.DecompileCommand.ExecuteAsync(null);
            Assert.That(model.Status, Does.StartWith("Completed"), model.Status);
            Assert.That(model.Procedures.Count, Is.GreaterThan(0));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<TextBox>().Any(box =>
                box.Text?.Contains("return", StringComparison.Ordinal) == true), Is.True,
                "The docked document must render real decompiler output. Visible text boxes: " +
                string.Join(" | ", window.GetVisualDescendants().OfType<TextBox>().Select(box => box.Text)));
            model.SelectedProcedure = model.Procedures.First();
            await model.OpenProcedureCommand.ExecuteAsync(null);
            await model.DisassemblyCommand.ExecuteAsync(null);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text?.Contains("mov", StringComparison.Ordinal) == true), Is.True);
            await model.MemoryCommand.ExecuteAsync(null);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text?.Contains("B8 2A", StringComparison.Ordinal) == true), Is.True);
            model.RenameText = "gui_answer";
            await model.RenameCommand.ExecuteAsync(null);
            Assert.That(model.Procedures.Select(procedure => procedure.Name), Does.Contain("gui_answer"), model.Status);
        }
        finally { window.Close(); }
    }

    private static void WriteElf(string path)
    {
        var bytes = new byte[126];
        bytes[0] = 0x7F;
        bytes[1] = (byte) 'E';
        bytes[2] = (byte) 'L';
        bytes[3] = (byte) 'F';
        bytes[4] = 2;
        bytes[5] = 1;
        bytes[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 62);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), 0x400078);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(52), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(58), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(68), 5);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(80), 0x400000);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(88), 0x400000);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(96), (ulong) bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(104), (ulong) bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(112), 0x1000);
        new byte[] { 0xB8, 42, 0, 0, 0, 0xC3 }.CopyTo(bytes, 120);
        File.WriteAllBytes(path, bytes);
    }
}
