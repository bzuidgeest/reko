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
                var list = picker.GetVisualDescendants().OfType<ListBox>().Single();
                Assert.That(list.ItemCount, Is.EqualTo(model.AvailableProjects.Count));
                list.SelectedItem = model.AvailableProjects.Single(s => s.Id == id);
                picker.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
                    .RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await picking;
            }
            Assert.That(model.AvailableProjects.Single().Id, Is.EqualTo(id));
            Assert.That(model.SelectedSession, Is.Null);
            Assert.That(model.ProjectNodes, Is.Empty);
            await Pick("Cancel");
            await model.RefreshCommand.ExecuteAsync(null);
            Assert.That(model.Sessions, Is.Empty);
            Assert.That(model.ProjectNodes, Is.Empty);
            Assert.That(model.Diagnostics, Is.Empty);
            Assert.That(model.SelectedProgram, Is.Null);
            await Pick("Open new project…");
            Assert.That(model.SelectedSession!.Id, Is.Not.EqualTo(id), model.Status);
            Assert.That(model.ProjectNodes.Single().SessionId, Is.EqualTo(model.SelectedSession.Id));
            await Pick("Open project");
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

    [AvaloniaTest]
    public Task SharedHostStartWindowRemovesLocalEntriesAndKeepsHostProject() => WithSharedHost(async (host, token) =>
    {
        var gui = await host.ConnectOrStartAsync(token);
        var project = await gui.OpenBinaryAsync(binary, token);
        var path = Path.Combine(SharedHost.Home, "workspace.json");
        var prefs = new WorkspacePreferences(path);
        prefs.Remember(new(project.ProjectPath!));
        prefs.Remember(new(Path.Combine(SharedHost.Home, "moved.dcproject")));
        var pending = new TaskCompletionSource<string?>();
        using var model = new MainViewModel(gui, () => pending.Task, preferences: prefs);
        await model.ConnectAsync();
        var start = new StartWindow();
        start.Show();
        try
        {
            start.Attach(model, () => Assert.Fail("Removing a project must not open it."));
            var shared = start.FindControl<StackPanel>("Shared")!;
            var recent = start.FindControl<StackPanel>("Recent")!;
            static void Remove(Button row)
            {
                var item = row.ContextMenu!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Remove from list"));
                item.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            }
            Remove(recent.Children.OfType<Button>().First());
            Assert.That(new WorkspacePreferences(path).Data.RecentInputs.Single().Path, Is.EqualTo(project.ProjectPath));
            var open = start.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Open a binary")
                .FindAncestorOfType<Button>()!;
            open.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            start.UpdateLayout();
            foreach (var button in new[] { shared.Children.OfType<Button>().Single(), start.FindControl<Button>("SharedHeader")! })
            {
                Assert.That(button.IsEffectivelyEnabled, Is.False);
                var presenter = button.GetVisualDescendants().OfType<global::Avalonia.Controls.Presenters.ContentPresenter>().First();
                Assert.That((presenter.Background as global::Avalonia.Media.ISolidColorBrush)?.Color.A, Is.EqualTo(0));
            }
            pending.SetResult(null);
            while (!open.IsEffectivelyEnabled) await Task.Delay(10, token);
            Remove(shared.Children.OfType<Button>().Single());
            await model.RefreshCommand.ExecuteAsync(null);
            Assert.That(shared.Children.OfType<Button>(), Is.Empty);
            Assert.That(recent.Children.OfType<Button>(), Is.Empty);
            var saved = new WorkspacePreferences(path);
            Assert.That(saved.Data.HiddenStartProjects, Does.Contain(project.Id));
            Assert.That(saved.Data.RecentInputs, Is.Empty);
            Assert.That(File.Exists(project.ProjectPath), Is.True);
            Assert.That((await gui.ListSessionsAsync(token)).Single().Id, Is.EqualTo(project.Id));
            await model.JoinProjectAsync(project.Id);
            Assert.That(new WorkspacePreferences(path).Data.HiddenStartProjects, Is.Empty);
        }
        finally
        {
            pending.TrySetResult(null);
            start.Close();
        }
    });

    [AvaloniaTest]
    public Task SharedHostStartWindowWaitsForSelection() => WithSharedHost(async (host, token) =>
    {
        var gui = await host.ConnectOrStartAsync(token);
        var project = await gui.OpenBinaryAsync(binary, token);
        var picks = 0;
        using var model = new MainViewModel(gui, () =>
        {
            picks++;
            return Task.FromResult<string?>(null);
        });
        await model.ConnectAsync();
        var start = new StartWindow();
        var window = new MainWindow { DataContext = model };
        start.Show();
        try
        {
            bool loadingAtHandoff = false;
            start.Attach(model, () =>
            {
                loadingAtHandoff = model.IsBusy && model.SelectedSession is not null;
                window.Show();
            });
            var open = start.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Open a binary")
                .FindAncestorOfType<Button>()!;
            open.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(picks, Is.EqualTo(1));
            Assert.That(window.IsVisible, Is.False);
            Assert.That(start.IsVisible, Is.True);
            Assert.That(model.SelectedSession, Is.Null);

            var search = start.FindControl<TextBox>("Search")!;
            var shared = start.FindControl<StackPanel>("Shared")!;
            search.Text = "no-such-project";
            while (shared.Children.OfType<Button>().Any()) await Task.Delay(10, token);
            search.Text = Path.GetFileName(binary);
            while (!shared.Children.OfType<Button>().Any()) await Task.Delay(10, token);
            shared.Children.OfType<Button>().Single().RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            while (!window.IsVisible) await Task.Delay(10, token);
            Assert.That(loadingAtHandoff, Is.True);
            while (model.IsBusy) await Task.Delay(10, token);
            Assert.That(model.SelectedSession!.Id, Is.EqualTo(project.Id));
            Assert.That(model.Sessions, Has.Count.EqualTo(1));
        }
        finally
        {
            start.Close();
            window.Close();
        }
    });

    [AvaloniaTest]
    public Task SharedHostRediscoveryKeepsExistingClientsAndLocalSelection() => WithSharedHost(async (host, token) =>
    {
        var gui = await SharedHost.ConnectAsync(token);
        var original = gui.SharedInstanceId!.Value;
        using var model = new MainViewModel(gui, () => Task.FromResult<string?>(binary));
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        var first = model.SelectedSession!.Id;
        await using var adapter = await StartAdapter(token);
        await Call<SessionInfo>(adapter, "reko_select_session", token, new() { ["sessionId"] = first });

        Assert.That(await host.ShutdownAsync(token), Is.True);
        while (model.IsConnected) await Task.Delay(50, token);
        var offline = await adapter.CallToolAsync("reko_discover_projects", new Dictionary<string, object?>(), cancellationToken: token);
        Assert.That(offline.IsError, Is.True);
        Assert.That(offline.Content.OfType<TextContentBlock>().Single().Text, Does.Contain("shared host is unavailable"));
        Assert.That(await host.ShutdownAsync(token), Is.False, "Neither watcher nor MCP should restart a stopped host.");

        var replacement = await host.ConnectOrStartAsync(token);
        Assert.That(replacement.SharedInstanceId, Is.Not.EqualTo(original));
        var choices = await Call<ProjectChoices>(adapter, "reko_discover_projects", token);
        Assert.That(choices.Host.InstanceId, Is.EqualTo(replacement.SharedInstanceId));
        Assert.That(choices.SelectedSessionId, Is.EqualTo(first));
        var path = Path.Combine(SharedHost.Home, "other.elf");
        File.Copy(binary, path);
        var other = await replacement.OpenBinaryAsync(path, token);
        while (!model.IsConnected || model.AvailableProjects.Count != 2) await Task.Delay(50, token);
        Assert.That(gui.SharedInstanceId, Is.EqualTo(replacement.SharedInstanceId));
        Assert.That(model.SelectedSession!.Id, Is.EqualTo(first));
        Assert.That(model.ProjectNodes.Single().SessionId, Is.EqualTo(first));
        Assert.That(Assert.ThrowsAsync<HostException>(() => gui.ShutdownAsync(original, token))!.Code, Is.EqualTo("WrongInstance"));
        await replacement.CloseSessionAsync(new(first, choices.Projects.Single().Revision), token);
        while (model.SelectedSession is not null) await Task.Delay(50, token);
        Assert.That(model.ProjectNodes, Is.Empty);
        Assert.That(model.AvailableProjects.Single().Id, Is.EqualTo(other.Id));
        Assert.That((await Call<ProjectChoices>(adapter, "reko_discover_projects", token)).SelectedSessionId, Is.Null);
    });

    [AvaloniaTest]
    public Task SharedHostRestoresDocumentsOnlyAfterJoin() => WithSharedHost(async (host, token) =>
    {
        var gui = await host.ConnectOrStartAsync(token);
        var path = Path.Combine(SharedHost.Home, "workspace.json");
        Guid id;
        using (var first = new MainViewModel(gui, () => Task.FromResult<string?>(binary), preferences: new WorkspacePreferences(path)))
        {
            await first.ConnectAsync();
            await first.OpenCommand.ExecuteAsync(null);
            id = first.SelectedSession!.Id;
            await first.MemoryCommand.ExecuteAsync(null);
            Assert.That(first.OpenDocuments.OfType<MemoryDocument>().Any(), Is.True, first.Status);
            first.SaveWorkspacePreferences();
        }
        using var second = new MainViewModel(gui, () => Task.FromResult<string?>(null), preferences: new WorkspacePreferences(path));
        await second.ConnectAsync();
        Assert.That(second.OpenDocuments.OfType<MemoryDocument>(), Is.Empty);
        Assert.That(second.SelectedSession, Is.Null);
        await second.JoinProjectAsync(id);
        Assert.That(second.OpenDocuments.OfType<MemoryDocument>().Single().SessionId, Is.EqualTo(id), second.Status);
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
            Assert.That(Assert.ThrowsAsync<HostException>(() => attached.GetHostInfoAsync(token))!.Code, Is.EqualTo("HostUnavailable"));
            registration["version"] = WireProtocol.Version;
            await File.WriteAllTextAsync(entry, registration.ToJsonString(), token);
            Assert.That((await attached.GetHostInfoAsync(token)).InstanceId, Is.EqualTo(instance));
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
