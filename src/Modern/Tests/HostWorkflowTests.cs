using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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
            ["sessionId"] = session.Id, ["outputId"] = source.Id
        });
        Assert.That(chunk.Text, Does.Contain("return"));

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

    private static string CreateEndpoint()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"tcp://127.0.0.1:{port}";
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
        }
        finally { window.Close(); }
    }

    private static void WriteElf(string path)
    {
        var bytes = new byte[126];
        bytes[0] = 0x7F;
        bytes[1] = (byte)'E';
        bytes[2] = (byte)'L';
        bytes[3] = (byte)'F';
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
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(96), (ulong)bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(104), (ulong)bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(112), 0x1000);
        new byte[] { 0xB8, 42, 0, 0, 0, 0xC3 }.CopyTo(bytes, 120);
        File.WriteAllBytes(path, bytes);
    }
}
