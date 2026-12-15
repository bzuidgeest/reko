using System.Diagnostics;
using System.Security.Cryptography;
using Reko.Modern.Host;
using Reko.Modern.Client;
using System.Runtime.InteropServices;
using Reko.Modern.Protocol;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    if (args.Contains("--help"))
    {
        Console.WriteLine("Reko.Modern.Host --engine-directory PATH [--endpoint tcp://127.0.0.1:PORT] [--output-directory PATH] [--shared | --shutdown] [--keep-alive] [--frontend avalonia|mcp]...");
        Console.WriteLine("--shared publishes a foreground host for automatic discovery. --shutdown stops the registered host for this store.");
        Console.WriteLine("For explicit attachment set REKO_HOST_TOKEN or use --frontend to pass a generated token to child processes.");
        return 0;
    }
    if (args is ["--detach", .. var options])
        return await DetachAsync(options);
    var background = args is ["--background", ..];
    var startup = Console.Out;
    if (background)
    {
        if (!OperatingSystem.IsWindows()) SetSession();
        Console.SetIn(TextReader.Null);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
    }
    else Console.SetOut(Console.Error);
    var children = new List<Process>();
    Task[] exits = [];
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        string? engineDirectory = Environment.GetEnvironmentVariable("REKO_ENGINE_DIRECTORY");
        var endpoint = Environment.GetEnvironmentVariable("REKO_HOST_ENDPOINT") ?? WireProtocol.DefaultEndpoint;
        var outputDirectory = new SharedHost().Store;
        bool shared = false, shutdown = false;
        var frontends = new List<string>();
        var keepAlive = false;
        for (var i = 0; i < args.Length; ++i)
        {
            if (args[i] is "--background" or "--shared") { shared = true; continue; }
            if (args[i] == "--shutdown") { shutdown = true; continue; }
            if (args[i] == "--keep-alive")
            {
                keepAlive = true;
                continue;
            }
            if (i + 1 >= args.Length)
                throw new ArgumentException($"Missing value for {args[i]}.");
            var option = args[i++];
            switch (option)
            {
            case "--engine-directory": engineDirectory = args[i]; break;
            case "--endpoint": endpoint = args[i]; break;
            case "--output-directory": outputDirectory = args[i]; break;
            case "--frontend" when args[i] is "avalonia" or "mcp":
                if (!frontends.Contains(args[i])) frontends.Add(args[i]);
                break;
            default: throw new ArgumentException($"Unknown option or frontend: {option} {args[i]}");
            }
        }
        var registry = new SharedHost(outputDirectory);
        if (shutdown)
        {
            Console.Error.WriteLine(await registry.ShutdownAsync(stop.Token) ? "Shared host stopped." : "No shared host is running.");
            return 0;
        }
        if (shared && (frontends.Count != 0 || SharedHost.Explicit || args.Contains("--endpoint")))
            throw new ArgumentException("Shared hosts choose their own port and token. Launch clients independently.");
        if (engineDirectory is null)
            throw new ArgumentException("Provide --engine-directory or set REKO_ENGINE_DIRECTORY to an existing Reko command-line runtime.");
        var accessToken = Environment.GetEnvironmentVariable("REKO_HOST_TOKEN");
        if (!shared && accessToken is null && (frontends.Count == 0 || keepAlive))
            throw new ArgumentException("Set REKO_HOST_TOKEN when running without launched frontends or with --keep-alive so independent clients can reconnect.");
        accessToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var connection = new ConnectionOptions(endpoint, accessToken);
        connection.Validate();
        var frontendPaths = frontends.Select(FindFrontend).ToArray();
        // The invoking client already holds the startup lock for detached launches.
        using var startupLock = shared && !background ? await registry.LockAsync(stop.Token) : null;
        using var runtime = new EngineRuntime(engineDirectory);
        await using var sessions = new SessionManager(runtime, outputDirectory);
        var server = new RpcServer(connection, sessions, runtime, shared);
        bool published = false;
        var serving = server.RunAsync(stop.Token);
        try
        {
            await server.Ready;
            if (shared)
            {
                registry.Publish(sessions.InstanceId, connection with { Endpoint = server.Endpoint });
                published = true;
                startupLock?.Dispose();
                if (background) startup.WriteLine("ready");
            }
            Console.Error.WriteLine($"Reko host listening on {server.Endpoint}. Engine: {runtime.DirectoryPath}");
            foreach (var path in frontendPaths)
            {
                var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                {
                    UseShellExecute = false
                };
                start.ArgumentList.Add(path);
                start.Environment["REKO_HOST_ENDPOINT"] = endpoint;
                start.Environment["REKO_HOST_TOKEN"] = accessToken;
                children.Add(Process.Start(start) ?? throw new InvalidOperationException($"Could not start {path}."));
            }
            exits = children.Select(async child =>
            {
                await child.WaitForExitAsync();
                Console.Error.WriteLine($"Reko frontend exited (PID {child.Id}, code {child.ExitCode}).");
            }).ToArray();
            if (children.Count > 0 && !keepAlive)
            {
                await Task.WhenAny(serving, Task.WhenAll(exits));
                stop.Cancel();
            }
            await serving;
            return children.Any(child => child.HasExited && child.ExitCode != 0) ? 1 : 0;
        }
        finally
        {
            stop.Cancel();
            try { await serving; }
            finally { if (published) registry.Unpublish(); }
        }
    }
    catch (Exception exception)
    {
        if (background) startup.WriteLine($"Reko host failed: {exception.Message}");
        else Console.Error.WriteLine($"Reko host failed: {exception}");
        return 1;
    }
    finally
    {
        stop.Cancel();
        foreach (var child in children)
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
        await Task.WhenAll(exits);
        foreach (var child in children)
        {
            await child.WaitForExitAsync();
            child.Dispose();
        }
        Console.CancelKeyPress -= cancel;
    }
}

static string FindFrontend(string frontend)
{
    var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
        ?? throw new InvalidOperationException("Cannot determine the host build configuration.");
    var project = frontend == "avalonia" ? "Avalonia" : "Mcp";
    var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../",
        project, "bin", configuration, "net10.0", $"Reko.Modern.{project}.dll"));
    if (!File.Exists(path))
        throw new FileNotFoundException($"Build the modern solution before launching {frontend}.", path);
    return path;
}

// Use separate pipes even when invoked by a stdio transport. Only the launcher
// reads the private readiness line. No host inherits the MCP protocol streams.
static async Task<int> DetachAsync(string[] options)
{
    var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { typeof(RpcServer).Assembly.Location, "--background" }
    };
    foreach (var option in options) start.ArgumentList.Add(option);
    using var child = Process.Start(start) ?? throw new IOException("Cannot start the shared host.");
    var status = await child.StandardOutput.ReadLineAsync();
    if (status == "ready") return 0;
    Console.Error.WriteLine(status ?? "The background host exited without registering.");
    return 1;
}

[DllImport("libc", EntryPoint = "setsid")]
static extern int SetSession();
