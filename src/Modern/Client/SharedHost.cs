using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Reko.Modern.Protocol;

namespace Reko.Modern.Client;

// A store, not a document or frontend, is the unit of discovery and exclusive ownership.
public sealed class SharedHost
{
    internal sealed record Registration(int Version, Guid InstanceId, int ProcessId, string Store, ConnectionOptions Connection);
    private readonly string registry;
    private readonly string entry;
    public string Store { get; }
    public static string Home => Environment.GetEnvironmentVariable("REKO_MODERN_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Reko", "Modern");

    public SharedHost(string? store = null)
    {
        Store = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store ??
            Environment.GetEnvironmentVariable("REKO_SESSION_DIRECTORY") ?? Path.Combine(Home, "sessions")));
        registry = Path.GetFullPath(Path.Combine(Home, "hosts"));
        var key = OperatingSystem.IsWindows() ? Store.ToUpperInvariant() : Store;
        entry = Path.Combine(registry, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    public static bool Explicit => Environment.GetEnvironmentVariable("REKO_HOST_TOKEN") is not null
        || Environment.GetEnvironmentVariable("REKO_HOST_ENDPOINT") is not null;

    public static Task<HostClient> ConnectAsync(CancellationToken cancellation = default) =>
        Explicit ? Task.FromResult(new HostClient(ConnectionOptions.FromEnvironment()))
                 : new SharedHost().ConnectOrStartAsync(cancellation);

    private void PrepareRegistry()
    {
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var directory = Directory.CreateDirectory(registry);
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The host registry cannot be a link.");
            directory.SetAccessControl(acl);
        }
        else
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            var directory = Directory.CreateDirectory(registry, mode);
            if (directory.LinkTarget is not null || File.GetUnixFileMode(registry) != mode)
                throw new IOException($"The private host registry must be a directory with mode 0700: {registry}");
        }
    }

    // Only the process holding SessionManager's store lease publishes/removes a registration.
    public void Publish(Guid instanceId, ConnectionOptions connection)
    {
        PrepareRegistry();
        var temporary = entry + "." + instanceId.ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
                JsonSerializer.Serialize(stream, new Registration(WireProtocol.Version, instanceId,
                    Environment.ProcessId, Store, connection), WireProtocol.Json);
            File.Move(temporary, entry, true);
        }
        finally { File.Delete(temporary); }
    }

    public void Unpublish() => File.Delete(entry);

    public async Task<FileStream> LockAsync(CancellationToken token)
    {
        PrepareRegistry();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(entry + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (clock.Elapsed < TimeSpan.FromSeconds(45)) { await Task.Delay(80, token); }
        }
    }

    private async Task<HostClient?> ProbeAsync(CancellationToken token)
    {
        var item = await ResolveAsync(null, token);
        return item is null ? null : new HostClient(this, item);
    }

    // Existing clients only follow registrations. Polling a stopped host must never start it.
    internal Registration? ReadRegistration()
    {
        if (!File.Exists(entry)) return null;
        try
        {
            if (new FileInfo(entry) is { LinkTarget: not null } or { Length: > 16384 })
                return null;
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(entry) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                return null;
            Registration? item;
            using (var stream = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                item = JsonSerializer.Deserialize<Registration>(stream, WireProtocol.Json);
            if (item is not { Version: WireProtocol.Version, Connection: not null, ProcessId: > 0 }
                || item.InstanceId == Guid.Empty || !string.Equals(Store, item.Store,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return null;
            item.Connection.Validate();
            using var process = Process.GetProcessById(item.ProcessId);
            if (process.HasExited) return null;
            return item;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal async Task<Registration?> ResolveAsync(Registration? verified, CancellationToken token)
    {
        var item = ReadRegistration();
        if (item is null || item == verified) return item;
        try
        {
            // Do not send a bearer token to a port which may have been reassigned.
            var nonce = Guid.NewGuid();
            var probe = new HostClient(item.Connection with { AccessToken = "probe" }, TimeSpan.FromSeconds(2));
            var proof = await probe.CallAsync<HostProof>("host.probe", new HostChallenge(nonce), token);
            var expected = HostProof.Sign(SHA256.HashData(Encoding.UTF8.GetBytes(item.Connection.AccessToken)),
                nonce, item.InstanceId, item.ProcessId);
            return proof == expected && ReadRegistration() == item ? item : null;
        }
        catch (Exception e) when (e is JsonException or TimeoutException or NetMQ.NetMQException or HostException)
        {
            return null;
        }
    }

    private bool StoreAvailable()
    {
        if (!Directory.Exists(Store)) return true;
        try
        {
            using var lease = new FileStream(Path.Combine(Store, ".host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    // Called with the startup lock held. The host owns the store a little longer
    // than its registration, both during startup and while draining on shutdown.
    private async Task<HostClient?> FindOwnerAsync(CancellationToken token)
    {
        if (await ProbeAsync(token) is { } existing) return existing;
        for (var attempt = 0; attempt < 30 && !StoreAvailable(); ++attempt)
        {
            await Task.Delay(100, token);
            if (File.Exists(entry))
            {
                if (await ProbeAsync(token) is { } owner) return owner;
                break;
            }
        }
        if (!StoreAvailable())
            throw new InvalidOperationException("The session store has an unverified or incompatible owner. Check its version or attach using its endpoint and token.");
        Unpublish();
        return null;
    }

    public async Task<HostClient> ConnectOrStartAsync(CancellationToken token = default)
    {
        using var gate = await LockAsync(token);
        if (await FindOwnerAsync(token) is { } existing) return existing;
        await StartAsync(token);
        return await ProbeAsync(token)
            ?? throw new IOException("The new host failed identity verification.");
    }

    public async Task<bool> ShutdownAsync(CancellationToken token = default)
    {
        using var gate = await LockAsync(token);
        if (await FindOwnerAsync(token) is not { } host) return false;
        await host.ShutdownAsync(host.SharedInstanceId!.Value, token);
        for (var i = 0; i < 300; i++)
        {
            if (!File.Exists(entry) && StoreAvailable()) return true;
            await Task.Delay(100, token);
        }
        throw new TimeoutException("The shared host is still shutting down.");
    }

    private async Task StartAsync(CancellationToken token)
    {
        var root = Path.GetFullPath("../../../../", AppContext.BaseDirectory);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        const string assembly = "Reko.Modern.Host.dll";
        var host = Environment.GetEnvironmentVariable("REKO_HOST_PATH")
            ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, "Reko.Modern.Host.runtimeconfig.json"))
                ? Path.Combine(AppContext.BaseDirectory, assembly)
                : Path.Combine(root, "Host", "bin", configuration, "net10.0", assembly));
        var engine = Environment.GetEnvironmentVariable("REKO_ENGINE_DIRECTORY")
            ?? Path.GetFullPath("../Drivers/CmdLine/bin/x64/Release/net10.0", root);
        if (!File.Exists(host)) throw new FileNotFoundException("Build Reko Modern or set REKO_HOST_PATH to the host DLL.", host);
        if (!File.Exists(Path.Combine(engine, "reko.config")))
            throw new DirectoryNotFoundException("Build the command-line runtime or set REKO_ENGINE_DIRECTORY.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { Path.GetFullPath(host), "--detach", "--engine-directory", Path.GetFullPath(engine), "--output-directory", Store }
        };
        // A short-lived intermediate process breaks the MCP client's child-process tree.
        using var launcher = Process.Start(start) ?? throw new IOException("Could not launch Reko.");
        var error = launcher.StandardError.ReadToEndAsync(token);
        await launcher.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(45), token);
        if (launcher.ExitCode != 0)
            throw new IOException($"Could not launch the shared host: {await error}");
    }
}
