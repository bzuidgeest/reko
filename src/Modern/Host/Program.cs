using System.Diagnostics;
using System.Security.Cryptography;
using Reko.Modern.Host;
using Reko.Modern.Protocol;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    if (args.Contains("--help"))
    {
        Console.WriteLine("Reko.Modern.Host --engine-directory PATH [--endpoint tcp://127.0.0.1:PORT] [--output-directory PATH] [--keep-alive] [--frontend avalonia|mcp]...");
        Console.WriteLine("REKO_HOST_TOKEN supplies the access token. If omitted, a random token is passed only to launched frontends.");
        return 0;
    }
    Console.SetOut(Console.Error);
    var children = new List<Process>();
    Task[] exits = [];
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        string? engineDirectory = Environment.GetEnvironmentVariable("REKO_ENGINE_DIRECTORY");
        var endpoint = Environment.GetEnvironmentVariable("REKO_HOST_ENDPOINT") ?? WireProtocol.DefaultEndpoint;
        var outputDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reko", "Modern", "sessions");
        var frontends = new List<string>();
        var keepAlive = false;
        for (var i = 0; i < args.Length; ++i)
        {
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
        if (engineDirectory is null)
            throw new ArgumentException("Provide --engine-directory or set REKO_ENGINE_DIRECTORY to an existing Reko command-line runtime.");
        var accessToken = Environment.GetEnvironmentVariable("REKO_HOST_TOKEN");
        if (accessToken is null && (frontends.Count == 0 || keepAlive))
            throw new ArgumentException("Set REKO_HOST_TOKEN when running without launched frontends or with --keep-alive so independent clients can reconnect.");
        accessToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var connection = new ConnectionOptions(endpoint, accessToken);
        connection.Validate();
        var frontendPaths = frontends.Select(FindFrontend).ToArray();
        using var runtime = new EngineRuntime(engineDirectory);
        await using var sessions = new SessionManager(runtime, outputDirectory);
        var server = new RpcServer(connection, sessions, runtime);
        var serving = server.RunAsync(stop.Token);
        try
        {
            await server.Ready;
            Console.Error.WriteLine($"Reko host listening on {endpoint}. Engine: {runtime.DirectoryPath}");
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
            await serving;
        }
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Reko host failed: {exception}");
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
