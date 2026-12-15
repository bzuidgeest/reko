using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NUnit.Framework;
using Reko.Modern.Avalonia;
using Reko.Modern.Client;
using Reko.Modern.Mcp;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    // This nonparallel fixture restores the caller's environment even if a launch fails.
    private async Task WithSharedHost(Func<SharedHost, CancellationToken, Task> test)
    {
        var home = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string?>
        {
            ["REKO_MODERN_HOME"] = home,
            ["REKO_ENGINE_DIRECTORY"] = runtime!.DirectoryPath,
            ["REKO_HOST_PATH"] = typeof(Host.RpcServer).Assembly.Location,
            ["REKO_SESSION_DIRECTORY"] = null, ["REKO_HOST_ENDPOINT"] = null, ["REKO_HOST_TOKEN"] = null
        };
        var original = env.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in env) Environment.SetEnvironmentVariable(key, value);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var host = new SharedHost();
            try { await test(host, timeout.Token); }
            finally { await host.ShutdownAsync(); }
        }
        finally
        {
            foreach (var (key, value) in original) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static Task<McpClient> StartAdapter(CancellationToken token) =>
        McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Shared Reko",
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [typeof(DecompilerTools).Assembly.Location]
        }), cancellationToken: token);

    private static async Task<T> Call<T>(McpClient adapter, string tool, CancellationToken token,
        Dictionary<string, object?>? args = null)
    {
        var result = await adapter.CallToolAsync(tool, args ?? [], cancellationToken: token);
        var text = string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.That(result.IsError, Is.Not.True, text);
        return JsonSerializer.Deserialize<T>(text, WireProtocol.Json)!;
    }

    [AvaloniaTest]
    public Task SharedHostGuiFirst() => WithSharedHost(async (host, token) =>
    {
        var gui = await SharedHost.ConnectAsync(token);
        var info = await gui.GetHostInfoAsync(token);
        await using var adapter = await StartAdapter(token);
        SessionInfo first;
        using (var model = new MainViewModel(gui, () => Task.FromResult<string?>(binary)))
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            first = model.SelectedSession!;
            var choices = await Call<ProjectChoices>(adapter, "reko_discover_projects", token);
            Assert.That(choices.Host.InstanceId, Is.EqualTo(info.InstanceId));
            Assert.That(choices.Projects.Single().Id, Is.EqualTo(first.Id));
            var selected = await Call<SessionInfo>(adapter, "reko_select_session", token, new() { ["sessionId"] = first.Id });
            Assert.That(selected.Id, Is.EqualTo(first.Id));
        }
        var afterClose = await Call<ProjectChoices>(adapter, "reko_discover_projects", token);
        Assert.That(afterClose.SelectedSessionId, Is.EqualTo(first.Id));
        Assert.That(afterClose.Host.InstanceId, Is.EqualTo(info.InstanceId));
        Assert.That(Assert.ThrowsAsync<HostException>(() => gui.ShutdownAsync(Guid.NewGuid(), token))!.Code, Is.EqualTo("WrongInstance"));
        Assert.That(await Call<bool>(adapter, "reko_shutdown_host", token, new() { ["instanceId"] = info.InstanceId }), Is.True);
        while (Directory.EnumerateFiles(Path.Combine(SharedHost.Home, "hosts"), "*.json").Any())
            await Task.Delay(50, token);
        Assert.That(await host.ShutdownAsync(token), Is.False);
        var reopened = await SharedHost.ConnectAsync(token);
        Assert.That((await reopened.GetHostInfoAsync(token)).InstanceId, Is.Not.EqualTo(info.InstanceId));
        Assert.That((await reopened.GetSessionAsync(first.Id, token)).Revision, Is.EqualTo(first.Revision));
    });

    [AvaloniaTest]
    public Task SharedHostMcpFirstAndPicker() => WithSharedHost(async (host, token) =>
    {
        Guid id, instance;
        HostClient gui;
        await using (var adapter = await StartAdapter(token))
        {
            id = (await Call<SessionInfo>(adapter, "reko_open_binary", token, new() { ["path"] = binary })).Id;
            instance = (await Call<HostInfo>(adapter, "reko_host_info", token)).InstanceId;
            Assert.That((await Call<ProjectChoices>(adapter, "reko_discover_projects", token)).SelectedSessionId, Is.EqualTo(id));
            gui = await SharedHost.ConnectAsync(token);
        }
        Assert.That((await gui.GetHostInfoAsync(token)).InstanceId, Is.EqualTo(instance));
        var secondPath = Path.Combine(host.Store, "..", "second.elf");
        File.Copy(binary, secondPath);
        using var model = new MainViewModel(gui, () => Task.FromResult<string?>(secondPath));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            async Task Pick(string label)
            {
                var picking = window.PickProjectAsync();
                var picker = window.OwnedWindows.Single();
                picker.UpdateLayout();
                picker.GetVisualDescendants().OfType<ListBox>().Single().SelectedItem = model.Sessions.Single(s => s.Id == id);
                picker.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
                    .RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await picking;
            }
            await Pick("Cancel");
            Assert.That(model.Sessions, Has.Count.EqualTo(1));
            await Pick("Open new project…");
            Assert.That(model.SelectedSession!.Id, Is.Not.EqualTo(id), model.Status);
            await Pick("Join project");
            Assert.That(model.SelectedSession!.Id, Is.EqualTo(id));
            Assert.That(model.SelectedProjectNode!.SessionId, Is.EqualTo(id));
            await using var restarted = await StartAdapter(token);
            var choices = await Call<ProjectChoices>(restarted, "reko_discover_projects", token);
            Assert.That(choices.Host.InstanceId, Is.EqualTo(instance));
            Assert.That(choices.Projects, Has.Length.EqualTo(2));
            Assert.That(choices.SelectedSessionId, Is.Null);
        }
        finally { window.Close(); }
    });

    [Test]
    public Task SharedHostCrashAndIncompatibleLiveOwner() => WithSharedHost(async (host, token) =>
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { typeof(Host.RpcServer).Assembly.Location, "--shared" },
            RedirectStandardError = true
        };
        using var foreground = Process.Start(start)!;
        Guid instance, session;
        try
        {
            var ready = await foreground.StandardError.ReadLineAsync(token);
            Assert.That(ready, Does.Contain("Reko host listening"));
            var attached = await SharedHost.ConnectAsync(token);
            instance = (await attached.GetHostInfoAsync(token)).InstanceId;
            session = (await attached.OpenBinaryAsync(binary, token)).Id;
            var entry = Directory.EnumerateFiles(Path.Combine(SharedHost.Home, "hosts"), "*.json").Single();
            var registration = JsonNode.Parse(await File.ReadAllTextAsync(entry, token))!;
            registration["version"] = WireProtocol.Version + 1;
            await File.WriteAllTextAsync(entry, registration.ToJsonString(), token);
            Assert.ThrowsAsync<InvalidOperationException>(() => SharedHost.ConnectAsync(token));
            Assert.That(File.Exists(entry), Is.True);
            Assert.That((await attached.GetHostInfoAsync(token)).InstanceId, Is.EqualTo(instance));
            registration["version"] = WireProtocol.Version;
            await File.WriteAllTextAsync(entry, registration.ToJsonString(), token);
        }
        finally
        {
            if (!foreground.HasExited) foreground.Kill();
            await foreground.WaitForExitAsync(token);
        }
        var replacement = await SharedHost.ConnectAsync(token);
        Assert.That((await replacement.GetHostInfoAsync(token)).InstanceId, Is.Not.EqualTo(instance));
        Assert.That((await replacement.ListSessionsAsync(token)).Single().Id, Is.EqualTo(session));
    });

    [Test]
    public Task SharedHostConcurrentStartupAndStaleRegistry() => WithSharedHost(async (host, token) =>
    {
        var first = StartAdapter(token);
        var second = StartAdapter(token);
        var gui = SharedHost.ConnectAsync(token);
        await using var a = await first;
        await using var b = await second;
        var id = (await (await gui).GetHostInfoAsync(token)).InstanceId;
        foreach (var adapter in new[] { a, b })
            Assert.That((await Call<HostInfo>(adapter, "reko_host_info", token)).InstanceId, Is.EqualTo(id));
        var registry = Path.Combine(SharedHost.Home, "hosts");
        var entry = Directory.GetFiles(registry, "*.json").Single();
        if (!OperatingSystem.IsWindows())
        {
            Assert.That(File.GetUnixFileMode(registry), Is.EqualTo((UnixFileMode)448));
            Assert.That(File.GetUnixFileMode(entry), Is.EqualTo((UnixFileMode)384));
        }
        var stale = JsonNode.Parse(await File.ReadAllTextAsync(entry, token))!;
        Assert.That(await host.ShutdownAsync(token), Is.True);
        Assert.That(File.Exists(entry), Is.False);
        // A live but unrelated explicit host has reused the stale port.
        stale["processId"] = Environment.ProcessId;
        stale["connection"]!["endpoint"] = connection.Endpoint;
        stale["connection"]!["accessToken"] = connection.AccessToken;
        foreach (var content in new[] { stale.ToJsonString(), "{broken", """{"version":999}""" })
        {
            await File.WriteAllTextAsync(entry, content, token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(entry, (UnixFileMode)384);
            var replacement = await SharedHost.ConnectAsync(token);
            var info = await replacement.GetHostInfoAsync(token);
            Assert.That(info.InstanceId, Is.Not.EqualTo(id).And.Not.EqualTo(sessions!.InstanceId));
            Assert.That(await host.ShutdownAsync(token), Is.True);
        }
    });
}
