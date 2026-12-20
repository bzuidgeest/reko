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
public sealed partial class HostWorkflowTests
{
    private readonly CancellationTokenSource stop = new();
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"reko-modern-test-{Guid.NewGuid():N}");
    private EngineRuntime? runtime;
    private SessionManager? sessions;
    private Task? serving;
    private HostClient client = null!;
    private ConnectionOptions connection = null!;
    private string binary = null!;
    private readonly string? oldProjects = Environment.GetEnvironmentVariable("REKO_PROJECTS_DIRECTORY");

    [AvaloniaTest]
    public async Task WorkspaceDialogsShowDraftsAndRestoreAppearance()
    {
        var path = Path.Combine(directory, "dialog-preferences.json");
        var preferences = new WorkspacePreferences(path);
        preferences.UpdateAppearance(new() { ["Memory"] = new("monospace", 16, "#FFFF00", "#112233") },
            new() { ["Open"] = "Ctrl+Shift+O", ["MarkType"] = "Ctrl+Shift+T" });
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary));
        var window = new MainWindow(new WorkspacePreferences(path)) { DataContext = model };
        window.Show();
        try
        {
            var dialogs = new WindowDialogs(window);
            var open = window.KeyBindings.Single(b => b.Gesture.ToString() == "Ctrl+Shift+O");
            Assert.That(open.Command, Is.SameAs(model.OpenCommand));
            var toolbar = window.FindControl<StackPanel>("MainToolbar")!;
            var buttons = toolbar.Children.OfType<Button>().ToArray();
            Assert.That(buttons.Select(b => b.Command), Is.EqualTo(new object[]
            {
                model.OpenCommand, model.SaveProjectCommand, model.RestartCommand, model.NextPhaseCommand, model.DecompileCommand
            }));
            Assert.That(buttons.All(b => b.Content is PathIcon && ToolTip.GetTip(b) is string), Is.True);
            Assert.That(ToolTip.GetTip(buttons[0]), Is.EqualTo("Open (Ctrl+Shift+O)"));
            Assert.That(ToolTip.GetTip(buttons[3]), Is.EqualTo("Scan program (F10)"));
            Assert.That(window.KeyBindings.Any(b => b.Gesture.ToString() == "Ctrl+O"), Is.False);
            Window Active()
            {
                var dialog = window.OwnedWindows.Single();
                dialog.UpdateLayout();
                return dialog;
            }
            void Click(string caption) => Active().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption))
                .RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            foreach (var menu in new[] { "OptionsMenu", "BindingsMenu" })
            {
                window.FindControl<MenuItem>(menu)!.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Click("OK");
                await Task.Yield();
            }
            var jumpInfo = new JumpTableInfo("00400000", 4, ["eax"], null, 1);
            var jump = dialogs.EditJumpTableAsync(jumpInfo, null, (address, width, count, basis) =>
                Task.FromResult(new[] { new JumpTableEntry("00400008", "ret"), new JumpTableEntry("00400009", "ret") }));
            Active().GetVisualDescendants().OfType<TextBox>().First().Text = "00400010";
            Active().GetVisualDescendants().OfType<ComboBox>().First().SelectedIndex = 0;
            Click("Preview");
            Assert.That(Active().GetVisualDescendants().OfType<ListBox>().Single().ItemCount, Is.EqualTo(2));
            Click("Save");
            var definition = (await jump)!.Table!;
            Assert.That(definition.IndexRegister, Is.EqualTo("eax"));
            Assert.That(definition.TableAddress, Is.EqualTo("00400010"));
            Assert.That(definition.Destinations, Is.EqualTo(new[] { "00400008", "00400009" }));
            jump = dialogs.EditJumpTableAsync(jumpInfo with { Table = definition }, null,
                (_, _, _, _) => throw new InvalidOperationException());
            Click("Remove");
            Assert.That((await jump)!.Table, Is.Null);
            var filter = dialogs.FilterDiagnosticsAsync(new());
            Active().GetVisualDescendants().OfType<CheckBox>().Single(b => Equals(b.Content, "Warnings")).IsChecked = false;
            Click("OK");
            Assert.That(await filter, Is.EqualTo(new DiagnosticFilter(Warnings: false)));
            filter = dialogs.FilterDiagnosticsAsync(new());
            Click("Cancel");
            Assert.That(await filter, Is.Null);
            var formats = await client.GetFormatsAsync();
            var raw = window.ChooseRawOptionsAsync(formats);
            var architecture = Active().GetVisualDescendants().OfType<ComboBox>().First();
            architecture.SelectedItem = "x86-real-16";
            Active().GetVisualDescendants().OfType<ComboBox>().Single(box => box.PlaceholderText == "Choose a model preset").SelectedItem = "80286";
            Click("Open");
            var selected = await raw;
            Assert.That(selected!.ProcessorOptions!["ISA"], Is.EqualTo("80286"));
            Assert.That(selected.ProcessorOptions["FPUCoproc"], Is.EqualTo("false"));
            var pathRaw = Path.Combine(directory, "properties.raw");
            File.WriteAllBytes(pathRaw, [0xC3]);
            var session = await client.OpenRawAsync(pathRaw, selected with { Platform = "ms-dos", LoadAddress = "0C00:0100", EntryPoint = "0C00:0100" });
            var properties = await client.GetProgramPropertiesAsync(new(session.Id, session.Programs.Single().Id));
            var editProperties = dialogs.EditProgramPropertiesAsync(properties, true);
            Active().GetVisualDescendants().OfType<CheckBox>().Single(box => Equals(box.Content, "Show instruction bytes")).IsChecked = true;
            Click("OK");
            var changed = await editProperties;
            Assert.That(changed!.ProcessorOptions!["ISA"], Is.EqualTo("80286"));
            Assert.That(changed.AssemblyOutput!.ShowBytes, Is.True);
            var preview = dialogs.EditStructureAsync(draft => client.PreviewStructureAsync(draft));
            Active().GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "StructureName").Text = "Example";
            Click("Add field");
            var output = Active().GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "StructurePreview");
            for (int i = 0; i < 80 && output.Text?.Contains("struct Example") != true; ++i) await Task.Delay(25);
            Assert.That(output.Text, Does.Contain("struct Example"));
            Assert.That(output.Text!.Split("int32"), Has.Length.EqualTo(3));
            Click("Close");
            await preview;
            var segment = dialogs.EditSegmentAsync(new("text", "4000", 256, "ReadExecute", 8), "x86", new(["x86"], []));
            Assert.That(Active().GetVisualDescendants().OfType<TextBox>().Select(t => t.Text), Does.Contain("100"));
            Click("Close");
            await segment;
            var symbols = dialogs.SelectSymbolsAsync(await client.GetSymbolSourcesAsync(), _ => Task.FromResult<SymbolProvider[]>([]));
            Click("Cancel");
            Assert.That(await symbols, Is.Null);
            var browse = dialogs.SelectArchiveMemberAsync("test.tar", [new("file", "file", 12, null)]);
            var tree = Active().GetVisualDescendants().OfType<TreeView>().Single();
            tree.SelectedItem = tree.Items[0];
            Click("Open");
            Assert.That(await browse.WaitAsync(TimeSpan.FromSeconds(1)), Is.EqualTo("file"));
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            await model.MemoryCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var hex = window.GetVisualDescendants().OfType<HexViewControl>().Single();
            Assert.That(hex.KeyBindings.Select(b => b.Gesture.ToString()), Does.Contain("Ctrl+Shift+T"));
            Assert.That(hex.GetValue(StyledView.PaletteProperty)!["Memory"].Size, Is.EqualTo(16));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ArchiveSelectionOpensOnlyTheChosenMember()
    {
        var path = Path.Combine(directory, "members.tar");
        using (var stream = File.Create(path))
        using (var writer = new System.Formats.Tar.TarWriter(stream, System.Formats.Tar.TarEntryFormat.Ustar))
            writer.WriteEntry(binary, "folder/test.elf");
        var listed = await client.OpenOrBrowseAsync(new(path));
        Assert.That(listed.Session, Is.Null);
        var member = listed.Entries!.Single().Children!.Single();
        Assert.That(member.Fragment, Is.EqualTo("folder/test.elf"));
        Assert.That(member.Length, Is.EqualTo(new FileInfo(binary).Length));
        var dialogs = new ScriptedDialogs();
        var preferences = new WorkspacePreferences(Path.Combine(directory, "archive-recent.json"));
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path), preferences: preferences, dialogs: dialogs);
        await model.ConnectAsync();
        var count = model.Sessions.Count;
        await model.OpenCommand.ExecuteAsync(null);
        Assert.That(model.Sessions.Count, Is.EqualTo(count), "Cancelling must not create a session.");
        dialogs.ArchiveChoice = entries => entries.Single().Children!.Single().Fragment;
        await model.OpenCommand.ExecuteAsync(null);
        var opened = model.SelectedSession!;
        Assert.That(opened.Programs.Single().Architecture, Is.Not.Empty);
        Assert.That(model.RecentInputs.Single().Path, Is.EqualTo(opened.ProjectPath));
        dialogs.ArchiveChoice = _ => null;
        await model.OpenRecentCommand.ExecuteAsync(model.RecentInputs.Single());
        Assert.That(model.SelectedSession!.Id, Is.EqualTo(opened.Id));
        var second = new HostClient(connection);
        var regions = await second.GetSegmentsAsync(new(opened.Id, opened.Programs.Single().Id));
        Assert.That(regions, Is.Not.Empty);
        var project = Path.Combine(directory, "archive.dcproject");
        await client.SaveProjectAsync(new(opened.Id, project, opened.Revision));
        var restored = await client.OpenBinaryAsync(project);
        Assert.That(restored.Programs.Single().Architecture, Is.EqualTo(opened.Programs.Single().Architecture));
    }

    [Test]
    public async Task DialogCatalogsAndStructurePreviewComeFromHost()
    {
        var type = await client.CheckTypeAsync("i32");
        Assert.That(type.Valid, Is.True);
        Assert.That(type.Name, Does.Contain("32"));
        Assert.That((await client.CheckTypeAsync("")).Valid, Is.False);
        var sources = await client.GetSymbolSourcesAsync();
        Assert.That(sources.Sources.Select(s => s.Name), Does.Contain("pdb"));
        Assert.That(sources.Assemblies, Does.Contain("Reko.Core.dll"));
        Assert.That(await client.GetSymbolClassesAsync(new("Reko.Core.dll")), Is.Empty);
        Assert.That(Assert.ThrowsAsync<HostException>(() => client.GetSymbolClassesAsync(new("../Reko.Core.dll")))!.Code,
            Is.EqualTo("NoSymbolSource"));
        var result = await client.PreviewStructureAsync(new("Point", [
            new("0x10", "int32", "y", "second"), new("8", "int32", "x", "first"), new("?", "char", "z", "")]));
        Assert.That(result.Text, Does.Contain("struct Point").And.Contain("// 0x10: second").And.Contain("// ???"));
        Assert.That(result.Text.IndexOf("int32 x;"), Is.LessThan(result.Text.IndexOf("int32 y;")));
    }


    [OneTimeSetUp]
    public async Task StartHost()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var engine = Environment.GetEnvironmentVariable("REKO_ENGINE_DIRECTORY")
            ?? Path.Combine(root, "src/Drivers/CmdLine/bin/x64/Release/net10.0");
        runtime = new EngineRuntime(engine);
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("REKO_PROJECTS_DIRECTORY", Path.Combine(directory, "Projects"));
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
        Environment.SetEnvironmentVariable("REKO_PROJECTS_DIRECTORY", oldProjects);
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

    [Test]
    public async Task ScanAndFinishAreSharedAndPreserveProcedureIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = await client.OpenBinaryAsync(binary, timeout.Token);
        var second = new HostClient(connection);
        var before = await second.GetStateAsync(timeout.Token);
        var scan = await client.ScanAsync(session.Id, timeout.Token);
        var scanned = await second.WaitForJobAsync(scan.Id, timeout.Token);
        Assert.That(scanned.State, Is.EqualTo(JobState.Completed), scanned.Error);
        session = await second.GetSessionAsync(session.Id, timeout.Token);
        Assert.That(session.AnalysisStage, Is.EqualTo(AnalysisStage.Scanned));
        var procedures = await second.GetProceduresAsync(session.Id, token: timeout.Token);
        Assert.That(procedures.Total, Is.GreaterThan(0));
        var stale = Assert.ThrowsAsync<HostException>(() => second.GetProceduresAsync(
            new ProcedureRequest(session.Id, ExpectedRevision: session.Revision - 1), timeout.Token));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
        var early = Assert.ThrowsAsync<HostException>(() => second.ListOutputsAsync(session.Id));
        Assert.That(early!.Code, Is.EqualTo("NotReady"));
        var duplicate = Assert.ThrowsAsync<HostException>(() => second.ScanAsync(session.Id));
        Assert.That(duplicate!.Code, Is.EqualTo("AlreadyStarted"));
        var changes = await second.GetChangesAsync(new(before.InstanceId, before.Sequence, WaitMilliseconds: 0), timeout.Token);
        Assert.That(changes.Changes.Any(change => change.SessionId == session.Id && change.Kind == "JobCompleted"), Is.True);

        var finish = await second.DecompileAsync(session.Id, timeout.Token);
        var completed = await client.WaitForJobAsync(finish.Id, timeout.Token);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        var oldScan = await second.GetJobAsync(scan.Id, timeout.Token);
        Assert.That(oldScan.State, Is.EqualTo(scanned.State));
        Assert.That(oldScan.Stage, Is.EqualTo(scanned.Stage));
        Assert.That(oldScan.Diagnostics, Is.EqualTo(scanned.Diagnostics));
        Assert.That((await client.GetSessionAsync(session.Id, timeout.Token)).AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        var finished = await client.GetProceduresAsync(session.Id, token: timeout.Token);
        foreach (var procedure in procedures.Items)
            Assert.That(finished.Items.Any(item => item.Address == procedure.Address && item.Id == procedure.Id), Is.True);
        Assert.That(await client.ListOutputsAsync(session.Id, timeout.Token), Is.Not.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ScannedSessionSurvivesRestartAndCanFinish(bool saveBeforeFinish)
    {
        var store = Path.Combine(directory, $"scanned-{Guid.NewGuid():N}");
        SessionInfo session;
        ProcedureInfo procedure;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            var scan = first.StartScan(session.Id);
            while (first.GetJob(scan.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
            var result = first.GetJob(scan.Id);
            Assert.That(result.State, Is.EqualTo(JobState.Completed), result.Error);
            session = first.GetSession(session.Id);
            procedure = first.GetProcedures(new(session.Id)).Items.First();
        }
        await using var second = new SessionManager(runtime!, store);
        Assert.That(second.GetSession(session.Id).AnalysisStage, Is.EqualTo(AnalysisStage.Scanned));
        Assert.That(second.GetProcedures(new(session.Id)).Items.Select(item => item.Id), Does.Contain(procedure.Id));
        if (saveBeforeFinish)
        {
            var path = Path.Combine(directory, $"scanned-project-{Guid.NewGuid():N}.dcproject");
            var saved = await second.SaveProjectAsync(new(session.Id, path, session.Revision));
            Assert.That(File.Exists(saved.Path), Is.True);
        }
        var finish = second.Start(session.Id);
        while (second.GetJob(finish.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
        var completed = second.GetJob(finish.Id);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        Assert.That(second.GetSession(session.Id).AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        Assert.That(second.GetProcedures(new(session.Id)).Items.Select(item => item.Id), Does.Contain(procedure.Id));
        Assert.That(second.ListOutputs(session.Id), Is.Not.Empty);
    }

    [Test]
    public async Task ScannedSessionRetainsCachedProceduresIfInputChanges()
    {
        var store = Path.Combine(directory, $"scanned-changed-{Guid.NewGuid():N}");
        var input = Path.Combine(directory, $"scanned-changed-{Guid.NewGuid():N}.elf");
        File.Copy(binary, input);
        SessionInfo session;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(input);
            var scan = first.StartScan(session.Id);
            while (first.GetJob(scan.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
            Assert.That(first.GetJob(scan.Id).State, Is.EqualTo(JobState.Completed));
        }
        File.WriteAllBytes(input, [0]);
        await using var second = new SessionManager(runtime!, store);
        Assert.That(second.GetProcedures(new(session.Id)).Items, Is.Not.Empty);
        var finish = second.Start(session.Id);
        while (second.GetJob(finish.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
        Assert.That(second.GetJob(finish.Id).State, Is.EqualTo(JobState.Failed));
        Assert.That(second.GetJob(finish.Id).Error, Does.Contain("changed"));
        Assert.That(second.GetProcedures(new(session.Id)).Items, Is.Not.Empty);
    }

    [Test]
    public async Task RestoreSkipsEntriesWithoutAProjectAndLeavesFilesUntouched()
    {
        var store = Path.Combine(directory, $"restore-{Guid.NewGuid():N}");
        SessionInfo project, unnamed;
        await using (var first = new SessionManager(runtime!, store))
        {
            project = await first.OpenAsync(binary);
            unnamed = await first.OpenAsync(binary);
        }
        var path = Path.Combine(store, unnamed.Id.ToString("N"), "session.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        manifest["info"]!.AsObject().Remove("projectPath");
        var original = manifest.ToJsonString(WireProtocol.Json);
        File.WriteAllText(path, original);
        await using var second = new SessionManager(runtime!, store);
        Assert.That(second.ListSessions().Single().Id, Is.EqualTo(project.Id));
        Assert.That(File.ReadAllText(path), Is.EqualTo(original));
    }

    [Test]
    public async Task ProjectInputEditsAreRevisionCheckedPersistedAndExported()
    {
        var store = Path.Combine(directory, $"project-edits-{Guid.NewGuid():N}");
        var secondBinary = Path.Combine(directory, $"second-{Guid.NewGuid():N}.elf");
        var metadata = Path.Combine(directory, $"metadata-{Guid.NewGuid():N}.xml");
        var script = Path.Combine(directory, $"script-{Guid.NewGuid():N}.py");
        var projectPath = Path.Combine(directory, $"edited-{Guid.NewGuid():N}.dcproject");
        var noScriptProject = Path.Combine(directory, $"no-script-{Guid.NewGuid():N}.dcproject");
        var invalidBinary = Path.Combine(directory, $"invalid-{Guid.NewGuid():N}.elf");
        File.Copy(binary, secondBinary);
        File.WriteAllText(invalidBinary, "not a binary");
        File.WriteAllText(metadata, "<?xml version=\"1.0\"?><library xmlns=\"http://schemata.jklnet.org/Decompiler\" />");
        File.WriteAllText(script, "pass\n");
        SessionInfo session;
        Guid secondId;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            var before = first.GetState();
            var originalId = session.Programs.Single().Id;
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, secondBinary, true, session.Revision));
            Assert.That(session.Programs, Has.Count.EqualTo(2));
            Assert.That(session.Programs[0].Id, Is.EqualTo(originalId));
            secondId = session.Programs[1].Id;
            var stale = Assert.ThrowsAsync<RequestException>(() =>
                first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, metadata, true, session.Revision - 1)));
            Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
            var duplicate = Assert.ThrowsAsync<RequestException>(() =>
                first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, secondBinary, true, session.Revision)));
            Assert.That(duplicate!.Code, Is.EqualTo("DuplicateProjectInput"));
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, metadata, true, session.Revision));
            var invalid = Assert.ThrowsAsync<RequestException>(() =>
                first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, invalidBinary, true, session.Revision)));
            Assert.That(invalid!.Code, Is.EqualTo("UnsupportedInput"));
            Assert.That(first.GetSession(session.Id).Revision, Is.EqualTo(session.Revision));
            Assert.That((await first.GetProjectDetailsAsync(new(session.Id))).Programs, Has.Count.EqualTo(2));
            session = first.GetSession(session.Id);
            await first.SaveProjectAsync(new(session.Id, noScriptProject, session.Revision));
            session = first.GetSession(session.Id);
            var originalProject = await first.OpenAsync(noScriptProject);
            var withoutMetadata = await first.EditProjectInputAsync(
                new(originalProject.Id, ProjectInputKind.Metadata, metadata, false, originalProject.Revision));
            Assert.That((await first.GetProjectDetailsAsync(new(withoutMetadata.Id))).MetadataFiles, Is.Empty);
            Assert.That(File.ReadAllText(noScriptProject), Does.Contain(Path.GetFileName(metadata)), "Editing must not rewrite the project file.");
            var originalBinary = await first.EditProjectInputAsync(
                new(originalProject.Id, ProjectInputKind.Binary, binary, false, withoutMetadata.Revision));
            Assert.That(originalBinary.Programs.Single().Id, Is.EqualTo(originalProject.Programs[1].Id), "Removing a program must keep the other program IDs.");
            Assert.That((await first.GetProjectDetailsAsync(new(originalProject.Id))).Programs.Single().Path, Is.EqualTo(secondBinary));
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, true, session.Revision));
            var details = await first.GetProjectDetailsAsync(new(session.Id));
            Assert.That(details.MetadataFiles, Does.Contain(metadata));
            Assert.That(details.ScriptFiles, Does.Contain(script));
            await first.SaveProjectAsync(new(session.Id, projectPath, session.Revision));
            session = first.GetSession(session.Id);
            var exported = await first.OpenAsync(projectPath);
            var exportedDetails = await first.GetProjectDetailsAsync(new(exported.Id));
            Assert.That(exportedDetails.Programs, Has.Count.EqualTo(2));
            Assert.That(exportedDetails.MetadataFiles, Does.Contain(metadata));
            Assert.That(exportedDetails.ScriptFiles, Does.Contain(script));
            var unscripted = await first.EditProjectInputAsync(new(exported.Id, ProjectInputKind.Script, script, false, exported.Revision));
            Assert.That((await first.GetProjectDetailsAsync(new(unscripted.Id))).ScriptFiles, Is.Empty);
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, false, session.Revision));
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, binary, false, session.Revision));
            Assert.That(session.Programs.Single().Id, Is.EqualTo(secondId));
            var changes = await first.GetChangesAsync(new(before.InstanceId, before.Sequence, WaitMilliseconds: 0), CancellationToken.None);
            Assert.That(changes.Changes.Count(item => item.Kind == "ProjectInputsChanged" && item.SessionId == session.Id), Is.EqualTo(5));
            var last = Assert.ThrowsAsync<RequestException>(() =>
                first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, secondBinary, false, session.Revision)));
            Assert.That(last!.Code, Is.EqualTo("InvalidProject"));
        }
        File.Delete(script);
        await using var restored = new SessionManager(runtime!, store);
        var restoredSession = restored.GetSession(session.Id);
        Assert.That(restoredSession.Programs.Single().Id, Is.EqualTo(secondId));
        var restoredDetails = await restored.GetProjectDetailsAsync(new(session.Id));
        Assert.That(restoredDetails.Programs.Single().Path, Is.EqualTo(secondBinary));
        Assert.That(restoredDetails.MetadataFiles, Does.Contain(metadata));
        Assert.That(restoredDetails.ScriptFiles, Is.Empty);
        var job = restored.Start(session.Id);
        while (restored.GetJob(job.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
        Assert.That(restored.GetJob(job.Id).State, Is.EqualTo(JobState.Completed), restored.GetJob(job.Id).Error);
        var locked = Assert.ThrowsAsync<RequestException>(() =>
            restored.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, metadata, false, restored.GetSession(session.Id).Revision)));
        Assert.That(locked!.Code, Is.EqualTo("AnalysisStarted"));
        Assert.That(File.Exists(binary), Is.True, "Removing an input must never delete it.");
        Assert.That(File.ReadAllText(projectPath), Does.Contain(Path.GetFileName(secondBinary)).And.Contain(Path.GetFileName(metadata)));
    }

    [Test]
    public async Task ChangedProjectInputIsRejectedAfterRestart()
    {
        var store = Path.Combine(directory, $"project-hashes-{Guid.NewGuid():N}");
        var metadata = Path.Combine(directory, $"metadata-{Guid.NewGuid():N}.xml");
        File.WriteAllText(metadata, "<?xml version=\"1.0\"?><library xmlns=\"http://schemata.jklnet.org/Decompiler\" />");
        SessionInfo session;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            session = await first.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, metadata, true, session.Revision));
        }
        File.AppendAllText(metadata, "\n");
        await using var restored = new SessionManager(runtime!, store);
        var changed = Assert.ThrowsAsync<RequestException>(() => restored.GetProjectDetailsAsync(new(session.Id)));
        Assert.That(changed!.Code, Is.EqualTo("InputChanged"));
        Assert.That(restored.GetSession(session.Id).Revision, Is.EqualTo(session.Revision));
    }

    [Test]
    public async Task HostProvidesSearchCallGraphResourcesAndRevisionCheckedSignatureEditing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = await client.OpenBinaryAsync(binary, timeout.Token);
        session = await client.SetAnalysisOptionsAsync(
            new(session.Id, new(ExtractResources: true), session.Revision), timeout.Token);
        Assert.That(session.AnalysisOptions?.ExtractResources, Is.True);
        var job = await client.DecompileAsync(session.Id, timeout.Token);
        var completed = await client.WaitForJobAsync(job.Id, timeout.Token);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        session = await client.GetSessionAsync(session.Id, timeout.Token);
        var procedure = (await client.GetProceduresAsync(session.Id, token: timeout.Token)).Items.First();

        var search = await client.SearchMemoryAsync(
            new(session.Id, procedure.ProgramId, "hex:B82A000000C3", Count: 1, ExpectedRevision: session.Revision), timeout.Token);
        Assert.That(search.Items, Has.Count.EqualTo(1));
        Assert.That(search.Items[0].Address, Is.EqualTo(procedure.Address));
        Assert.That(search.Total, Is.EqualTo(1));

        var graph = await client.GetCallGraphAsync(
            new(session.Id, procedure.ProgramId, Count: 1, ExpectedRevision: session.Revision), timeout.Token);
        Assert.That(graph.Nodes.Select(node => node.ProcedureId), Does.Contain(procedure.Id));

        var resources = await client.GetResourcesAsync(new(session.Id, procedure.ProgramId, ExpectedRevision: session.Revision), timeout.Token);
        Assert.That(resources.Items, Is.Not.Null);
        var unknownResource = Assert.ThrowsAsync<HostException>(() => client.ReadResourceAsync(
            new(session.Id, procedure.ProgramId, Guid.NewGuid()), timeout.Token));
        Assert.That(unknownResource!.Code, Is.EqualTo("UnknownResource"));

        var declaration = $"int {procedure.Name}(void)";
        session = await client.EditProcedureSignatureAsync(
            new(session.Id, procedure.Id, declaration, session.Revision), timeout.Token);
        Assert.That(session.Revision, Is.GreaterThan(2));
        var detail = await client.GetProcedureAsync(
            new(session.Id, procedure.Id, ExpectedRevision: session.Revision), timeout.Token);
        Assert.That(detail.Procedure.Signature, Is.EqualTo(declaration));
        Assert.That(detail.Source.Text, Does.Contain("int"));
        var stale = Assert.ThrowsAsync<HostException>(() => client.EditProcedureSignatureAsync(
            new(session.Id, procedure.Id, declaration, session.Revision - 1), timeout.Token));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
    }

    private string WriteJumpTableImage()
    {
        var path = Path.Combine(directory, "switch.raw");
        // jmp edx (no inferable table), two returns, signed offsets from 0x400010 and absolute pointers.
        File.WriteAllBytes(path, [0xFF, 0xE2, 0, 0, 0, 0, 0, 0, 0xC3, 0xC3, 0, 0,
            0xF8, 0xFF, 0xF9, 0xFF, 8, 0, 0x40, 0, 9, 0, 0x40, 0]);
        return path;
    }

    [Test]
    public async Task JumpTableAndAnnotationSurviveProjectSaveAndDriveScan()
    {
        var session = await client.OpenRawAsync(WriteJumpTableImage(), new("x86-protected-32", "elf-neutral", "00400000", "00400000"));
        var second = new HostClient(connection);
        var target = new AddressRequest(session.Id, session.Programs.Single().Id, "00400000");
        var info = await second.GetJumpTableAsync(target);
        Assert.That(info.Registers, Does.Contain("eax"));
        var preview = new PreviewJumpTableRequest(session.Id, target.ProgramId, target.Address, "00400010", 4, 2, null, info.Revision);
        var entries = await client.PreviewJumpTableAsync(preview);
        Assert.That(entries.Select(e => e.Address), Is.EqualTo(new[] { "00400008", "00400009" }));
        Assert.That(entries[0].Instruction, Does.Contain("ret"));
        var offsets = await client.PreviewJumpTableAsync(preview with { TableAddress = "0040000C", RelativeBase = "00400010", EntrySize = 2 });
        Assert.That(offsets, Is.EqualTo(entries));
        Assert.ThrowsAsync<HostException>(() => client.PreviewJumpTableAsync(preview with { Count = 3 }));
        Assert.ThrowsAsync<HostException>(() => client.GetJumpTableAsync(target with { Address = "00400008" }));
        var table = new JumpTableDefinition("0040000C", "eax", 2, offsets.Select(e => e.Address).ToArray());
        var edit = new SetJumpTableRequest(session.Id, target.ProgramId, target.Address, table, info.Revision);
        Assert.ThrowsAsync<HostException>(() => client.SetJumpTableAsync(edit with { Table = table with { IndexRegister = "bad" } }));
        session = await client.SetJumpTableAsync(edit);
        Assert.ThrowsAsync<HostException>(() => second.SetJumpTableAsync(edit with { Table = null }));
        session = await second.SetCommentAsync(new(session.Id, target.ProgramId, target.Address, "dispatch", session.Revision));
        var project = Path.Combine(directory, "switch.dcproject");
        await client.SaveProjectAsync(new(session.Id, project, session.Revision));
        var restored = await second.OpenBinaryAsync(project);
        var reopened = new AddressRequest(restored.Id, restored.Programs.Single().Id, target.Address);
        var saved = await client.GetJumpTableAsync(reopened);
        Assert.That(saved.Table?.EntrySize, Is.EqualTo(2));
        Assert.That(saved.Table!.IndexRegister, Is.EqualTo("eax"));
        Assert.That(saved.Table.TableAddress, Is.EqualTo(table.TableAddress));
        Assert.That(saved.Table.Destinations, Is.EqualTo(table.Destinations));
        Assert.That((await client.GetCommentAsync(reopened)).Text, Is.EqualTo("dispatch"));
        var job = await client.WaitForJobAsync((await client.ScanAsync(restored.Id)).Id);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var proc = (await client.GetProceduresAsync(restored.Id)).Items.First();
        var graph = await client.GetFlowGraphAsync(new(restored.Id, proc.Id));
        Assert.That(graph.Nodes.Select(n => n.Address), Does.Contain("00400008").And.Contain("00400009"));
        var current = await client.GetJumpTableAsync(target);
        await second.SetJumpTableAsync(edit with { Table = null, ExpectedRevision = current.Revision });
        Assert.That((await client.GetJumpTableAsync(target)).Table, Is.Null);
        var afterScan = await second.GetJumpTableAsync(reopened);
        var removed = await second.SetJumpTableAsync(new(restored.Id, reopened.ProgramId, reopened.Address, null, afterScan.Revision));
        await client.RestartAsync(new(restored.Id, removed.Revision));
        Assert.That((await second.GetJumpTableAsync(reopened)).Table, Is.Null);
        Assert.That((await second.GetCommentAsync(reopened)).Text, Is.EqualTo("dispatch"));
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
        await CheckDialogToolsAsync();
        var image = await Invoke<SessionInfo>("reko_open_raw", new()
        {
            ["path"] = WriteJumpTableImage(), ["architecture"] = "x86-protected-32", ["platform"] = "elf-neutral",
            ["loadAddress"] = "00400000", ["entryPoint"] = "00400000"
        });
        var jump = new Dictionary<string, object?>
        {
            ["sessionId"] = image.Id, ["programId"] = image.Programs.Single().Id, ["address"] = "00400000"
        };
        var annotation = await Invoke<CommentInfo>("reko_get_comment", jump);
        await Invoke<SessionInfo>("reko_set_comment", new(jump) { ["text"] = "switch", ["expectedRevision"] = annotation.Revision });
        var instruction = (await Invoke<DisassemblyPage>("reko_read_disassembly", new(jump) { ["count"] = 1 })).Items.Single();
        Assert.That(instruction.Annotation, Is.EqualTo("switch"));
        Assert.That(instruction.IsIndirectJump, Is.True);
        var table = await Invoke<JumpTableInfo>("reko_get_jump_table", jump);
        var entries = await Invoke<JumpTableEntry[]>("reko_preview_jump_table", new(jump)
        {
            ["tableAddress"] = "00400010", ["count"] = 2, ["entrySize"] = 4, ["expectedRevision"] = table.Revision
        });
        await Invoke<SessionInfo>("reko_set_jump_table", new(jump)
        {
            ["table"] = new JumpTableDefinition("00400010", "eax", 4, entries.Select(e => e.Address).ToArray()),
            ["expectedRevision"] = table.Revision
        });
        Assert.That((await Invoke<JumpTableInfo>("reko_get_jump_table", jump)).Table?.Destinations, Has.Length.EqualTo(2));
        Assert.That(tools.Select(tool => tool.Name), Does.Contain("reko_open_binary")
            .And.Contain("reko_search_memory").And.Contain("reko_call_graph")
            .And.Contain("reko_edit_procedure_signature").And.Contain("reko_list_resources")
            .And.Contain("reko_save_project").And.Contain("reko_list_imports").And.Contain("reko_scan"));
        var session = await Invoke<SessionInfo>("reko_open_binary", new Dictionary<string, object?> { ["path"] = binary });
        var job = await Invoke<JobInfo>("reko_scan", new Dictionary<string, object?> { ["sessionId"] = session.Id });
        while (job.State is JobState.Queued or JobState.Running)
        {
            await Task.Delay(100, timeout.Token);
            job = await Invoke<JobInfo>("reko_get_job", new Dictionary<string, object?> { ["jobId"] = job.Id });
        }
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        Assert.That((await Invoke<ProcedurePage>("reko_list_procedures", new() { ["sessionId"] = session.Id })).Items, Is.Not.Empty);
        job = await Invoke<JobInfo>("reko_decompile", new Dictionary<string, object?> { ["sessionId"] = session.Id });
        while (job.State is JobState.Queued or JobState.Running)
        {
            await Task.Delay(100, timeout.Token);
            job = await Invoke<JobInfo>("reko_get_job", new Dictionary<string, object?> { ["jobId"] = job.Id });
        }
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var report = await Invoke<DiagnosticReport>("reko_list_diagnostics", new()
        {
            ["sessionId"] = session.Id, ["errors"] = false, ["warnings"] = false, ["information"] = false
        });
        Assert.That(report.Items, Is.Empty);
        var scriptPath = Path.Combine(directory, $"mcp-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(scriptPath, "# project script", timeout.Token);
        var scriptSession = await Invoke<SessionInfo>("reko_open_binary", new() { ["path"] = binary });
        var patterns = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName, "mcp.pat");
        await File.WriteAllTextAsync(patterns, ZeroPattern, timeout.Token);
        foreach (var action in new[] { LibraryEdit.AddFile, LibraryEdit.Disable, LibraryEdit.RemoveFile })
        {
            scriptSession = await Invoke<SessionInfo>("reko_edit_signature_library", new()
            {
                ["sessionId"] = scriptSession.Id, ["expectedRevision"] = scriptSession.Revision,
                ["action"] = action.ToString(), ["path"] = patterns
            });
            var libraries = await Invoke<LibraryCatalog>("reko_list_signature_libraries", new() { ["sessionId"] = scriptSession.Id });
            var library = libraries.Files.SingleOrDefault(f => f.Path == patterns);
            if (action == LibraryEdit.RemoveFile)
                Assert.That(library, Is.Null);
            else
                Assert.That(library?.Enabled, Is.EqualTo(action == LibraryEdit.AddFile));
        }
        await Invoke<SessionInfo>("reko_edit_project_input", new()
        {
            ["sessionId"] = scriptSession.Id, ["kind"] = "Script", ["path"] = scriptPath,
            ["add"] = true, ["expectedRevision"] = scriptSession.Revision
        });
        var console = await Invoke<DiagnosticReport>("reko_list_diagnostics", new() { ["sessionId"] = scriptSession.Id });
        Assert.That(console.ConsoleOutput["Scripting"], Does.Contain(scriptPath));
        var projectFile = await Invoke<ProjectFileText>("reko_read_project_file", new()
        {
            ["sessionId"] = scriptSession.Id, ["path"] = scriptPath
        });
        Assert.That(projectFile.Text, Is.EqualTo(File.ReadAllText(scriptPath)));
        var added = Path.Combine(directory, $"mcp-created-{Guid.NewGuid():N}.py");
        var completed = (await Invoke<StateSnapshot>("reko_get_state", [])).Sessions.Single(s => s.Session.Id == session.Id).Session;
        var created = await Invoke<SessionInfo>("reko_create_script", new()
        {
            ["sessionId"] = session.Id, ["path"] = added, ["expectedRevision"] = completed.Revision
        });
        var edited = await Invoke<SessionInfo>("reko_write_script", new()
        {
            ["sessionId"] = session.Id, ["path"] = added, ["text"] = "# edited by MCP", ["expectedRevision"] = created.Revision
        });
        Assert.That(edited.AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        Assert.That(File.ReadAllText(added), Is.EqualTo("# edited by MCP"));
        await Invoke<SessionInfo>("reko_set_on_load_script", new()
        {
            ["sessionId"] = session.Id, ["programId"] = session.Programs.Single().Id, ["script"] = "msg \"test\"",
            ["enabled"] = false, ["expectedRevision"] = edited.Revision
        });
        var onLoad = await Invoke<ProgramProperties>("reko_program_properties", new()
        {
            ["sessionId"] = session.Id, ["programId"] = session.Programs.Single().Id
        });
        Assert.That(onLoad.OnLoadScript, Is.EqualTo("msg \"test\""));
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
        var filtered = await Invoke<ProcedurePage>("reko_list_procedures", new()
        {
            ["sessionId"] = session.Id, ["filter"] = "MCP_ANSWER", ["expectedRevision"] = renamed.Revision
        });
        Assert.That(filtered.Items.Select(item => item.Id), Does.Contain(procedure.Id));
        var memory = await Invoke<MemoryChunk>("reko_read_memory", new()
        {
            ["sessionId"] = session.Id,
            ["programId"] = procedure.ProgramId,
            ["address"] = procedure.Address,
            ["count"] = 6
        });
        Assert.That(memory.Bytes, Is.EqualTo(new byte[] { 0xB8, 42, 0, 0, 0, 0xC3 }));

        var hierarchy = await Invoke<CallHierarchyPage>("reko_call_hierarchy", new()
        {
            ["sessionId"] = session.Id, ["programId"] = procedure.ProgramId,
            ["procedureId"] = procedure.Id, ["expectedRevision"] = renamed.Revision
        });
        Assert.That(hierarchy.Focus.Name, Is.EqualTo("mcp_answer"));
        Assert.That(hierarchy.Callers.Total, Is.Zero);
        Assert.That(hierarchy.Callees.Total, Is.Zero);

        var procedureTarget = new Dictionary<string, object?> { ["sessionId"] = session.Id, ["procedureId"] = procedure.Id };
        var settings = await Invoke<ProcedureUser>("reko_get_procedure_settings", procedureTarget);
        Assert.That(settings.Name, Is.EqualTo("mcp_answer"));
        var registers = await Invoke<RegisterValues>("reko_get_register_values", procedureTarget);
        await Invoke<SessionInfo>("reko_set_register_values", new(procedureTarget)
        {
            ["values"] = new[] { new { register = "ecx", value = "2A" } }, ["expectedRevision"] = registers.Revision
        });
        var assumptions = await Invoke<RegisterValues>("reko_get_register_values", procedureTarget);
        Assert.That(assumptions.Values.Single(), Is.EqualTo(new RegisterValue("ecx", "2A")));

        async Task CheckDialogToolsAsync()
        {
            Assert.That(tools.Select(tool => tool.Name), Is.SupersetOf(new[]
            {
                "reko_open_or_browse", "reko_check_type", "reko_preview_structure", "reko_list_segments",
                "reko_list_symbol_sources", "reko_list_symbol_classes", "reko_load_symbols", "reko_set_program_properties",
                "reko_get_register_values", "reko_set_register_values", "reko_get_instruction_register_values",
                "reko_set_instruction_register_values", "reko_set_text_encoding", "reko_list_text_encodings"
            }));
            var preview = await Invoke<StructurePreview>("reko_preview_structure", new()
            {
                ["name"] = "Example",
                ["fields"] = new[] { new { offset = "0x4", name = "count", dataType = "int32", description = "length" } }
            });
            Assert.That(preview.Text, Does.Contain("int32 count;").And.Contain("0x4: length"));
            Assert.That((await Invoke<DeclarationCheck>("reko_check_type", new() { ["type"] = "i32" })).Valid, Is.True);
            Assert.That((await Invoke<DeclarationCheck>("reko_check_type", new() { ["type"] = "" })).Valid, Is.False);
            var asmPath = Path.Combine(directory, $"mcp-{launchThroughHost}.asm");
            File.WriteAllText(asmPath, "\t.i86\n\tret\n");
            var assembled = await Invoke<SessionInfo>("reko_open_assembler", new()
            {
                ["path"] = asmPath, ["architecture"] = "x86-real-16", ["loadAddress"] = "0800:0100"
            });
            var savedAsm = await Invoke<SavedProject>("reko_save_project", new()
            {
                ["sessionId"] = assembled.Id, ["expectedRevision"] = assembled.Revision, ["path"] = asmPath + ".dcproject"
            });
            var reopenedAsm = await Invoke<SessionInfo>("reko_open_binary", new() { ["path"] = savedAsm.Path });
            var asmDetails = await Invoke<ProjectDetails>("reko_project_details", new() { ["sessionId"] = reopenedAsm.Id });
            Assert.That(asmDetails.Programs.Single().AssemblerLoadAddress, Is.EqualTo("0800:0100"));
            Assert.That(asmDetails.Programs.Single().Path, Is.EqualTo(asmPath));
            var formats = await Invoke<FormatCatalog>("reko_list_formats", []);
            Assert.That(formats.ProcessorSettings!["x86-real-16"].Models.Select(model => model.Name), Does.Contain("8086"));
            var rawPath = Path.Combine(directory, $"options-{launchThroughHost}.raw");
            File.WriteAllBytes(rawPath, [0xC3]);
            var raw = await Invoke<SessionInfo>("reko_open_raw", new()
            {
                ["path"] = rawPath, ["architecture"] = "x86-real-16", ["platform"] = "ms-dos",
                ["loadAddress"] = "0C00:0100", ["entryPoint"] = "0C00:0100",
                ["processorOptions"] = new Dictionary<string, string> { ["Emulate8087"] = "false" }
            });
            var rawTarget = new Dictionary<string, object?> { ["sessionId"] = raw.Id, ["programId"] = raw.Programs.Single().Id };
            var rawSettings = await Invoke<ProgramProperties>("reko_program_properties", rawTarget);
            Assert.That(rawSettings.ProcessorOptions!["Emulate8087"], Is.EqualTo("false"));
            await Invoke<SessionInfo>("reko_set_program_properties", new(rawTarget)
            {
                ["platform"] = rawSettings.Platform, ["outputFilePolicy"] = null, ["heuristics"] = rawSettings.Heuristics,
                ["onLoadScriptEnabled"] = false, ["onLoadScript"] = null, ["expectedRevision"] = rawSettings.Revision,
                ["processorOptions"] = new Dictionary<string, string> { ["Emulate8087"] = "true" },
                ["assemblyOutput"] = new { showAddresses = true, showBytes = true, renderCanonically = false }
            });
            rawSettings = await Invoke<ProgramProperties>("reko_program_properties", rawTarget);
            Assert.That(rawSettings.ProcessorOptions!["Emulate8087"], Is.EqualTo("true"));
            Assert.That(rawSettings.AssemblyOutput, Is.EqualTo(new AssemblyOutputOptions(true, true, false)));
            var catalog = await Invoke<SymbolCatalog>("reko_list_symbol_sources", []);
            Assert.That(catalog.Sources.Select(s => s.Name), Does.Contain("pdb"));
            Assert.That(await Invoke<SymbolProvider[]>("reko_list_symbol_classes", new() { ["assembly"] = "Reko.Core.dll" }), Is.Empty);

            var path = Path.Combine(directory, $"mcp-{launchThroughHost}.tar");
            using (var stream = File.Create(path))
            using (var writer = new System.Formats.Tar.TarWriter(stream, System.Formats.Tar.TarEntryFormat.Ustar))
                writer.WriteEntry(binary, "sample.elf");
            var archive = await Invoke<OpenResult>("reko_open_or_browse", new() { ["path"] = path });
            Assert.That(archive.Session, Is.Null);
            var fragments = new[] { archive.Entries!.Single().Fragment };
            var member = (await Invoke<OpenResult>("reko_open_or_browse", new()
            {
                ["path"] = path, ["fragments"] = fragments
            })).Session!;
            var project = await Invoke<ProjectDetails>("reko_project_details", new() { ["sessionId"] = member.Id });
            Assert.That(project.Programs.Single().ArchiveFragments, Is.EqualTo(fragments));
            var target = new Dictionary<string, object?> { ["sessionId"] = member.Id, ["programId"] = member.Programs.Single().Id };
            Assert.That(await Invoke<SegmentInfo[]>("reko_list_segments", target), Is.Not.Empty);
            var properties = await Invoke<ProgramProperties>("reko_program_properties", target);
            await Invoke<SessionInfo>("reko_set_program_properties", new(target)
            {
                ["platform"] = properties.Platform, ["outputFilePolicy"] = "Segment", ["heuristics"] = properties.Heuristics,
                ["onLoadScriptEnabled"] = false, ["onLoadScript"] = null, ["expectedRevision"] = properties.Revision
            });
            properties = await Invoke<ProgramProperties>("reko_program_properties", target);
            Assert.That(properties.OutputFilePolicy, Is.EqualTo("Segment"));
            var encoding = properties.TextEncoding == "iso-8859-1" ? "utf-8" : "iso-8859-1";
            var edit = new Dictionary<string, object?>(target) { ["encoding"] = encoding, ["expectedRevision"] = properties.Revision };
            var updated = await Invoke<SessionInfo>("reko_set_text_encoding", edit);
            Assert.That(updated.Revision, Is.GreaterThan(properties.Revision));
            Assert.That((await Invoke<ProgramProperties>("reko_program_properties", target)).TextEncoding, Is.EqualTo(encoding));
            Assert.That((await mcp.CallToolAsync("reko_set_text_encoding", edit, cancellationToken: timeout.Token)).IsError, Is.True);
            if (!launchThroughHost)
            {
                var shared = await client.GetProgramPropertiesAsync(new(member.Id, member.Programs.Single().Id));
                Assert.That(shared.TextEncoding, Is.EqualTo(encoding));
                Assert.That(shared.Revision, Is.EqualTo(updated.Revision));
                var changed = await client.SetTextEncodingAsync(new(member.Id, shared.ProgramId, "utf-8", shared.Revision));
                var readBack = await Invoke<ProgramProperties>("reko_program_properties", target);
                Assert.That(readBack.TextEncoding, Is.EqualTo("utf-8"));
                Assert.That(readBack.Revision, Is.EqualTo(changed.Revision));
            }
        }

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
    public async Task RestoredTreeDefersAnalysisUntilExactSegmentCountsAreRequested(bool scanOnly)
    {
        var store = Path.Combine(directory, $"segment-preview-{Guid.NewGuid():N}");
        SessionInfo session;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            var job = scanOnly ? first.StartScan(session.Id) : first.Start(session.Id);
            while (first.GetJob(job.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
            Assert.That(first.GetJob(job.Id).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
        }

        await using var restored = new SessionManager(runtime!, store);
        var id = session.Programs.Single().Id;
        var request = new ProgramRequest(session.Id, id, DeferAnalysis: true);
        var preview = await restored.GetSegmentsAsync(request);
        Assert.That(preview.Sum(s => s.ProcedureCount), Is.Positive);
        Assert.That(preview.All(s => s.GlobalsDeferred), Is.True);
        Assert.That(await restored.GetSegmentsAsync(request), Is.EqualTo(preview), "A second client should still see a cold engine.");
        var exact = await restored.GetSegmentsAsync(new(session.Id, id));
        Assert.That(exact.All(s => !s.GlobalsDeferred), Is.True);
        Assert.That(await restored.GetSegmentsAsync(request), Is.EqualTo(exact));
        Assert.That(preview.Select(s => (s.Region, s.ProcedureCount)), Is.EqualTo(exact.Select(s => (s.Region, s.ProcedureCount))));
        foreach (var segment in exact)
        {
            var procedures = await restored.GetSegmentProceduresAsync(new(session.Id, id, segment.Region.Address));
            var globals = await restored.GetGlobalsAsync(new(session.Id, id, segment.Region.Address));
            Assert.That(segment.ProcedureCount, Is.EqualTo(procedures.Total));
            Assert.That(segment.GlobalCount, Is.EqualTo(globals.Total));
        }
        Assert.That(restored.GetSession(session.Id).Revision, Is.EqualTo(session.Revision));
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
            session = first.SetAnalysisOptions(new(session.Id, new(ExtractResources: true), session.Revision));
            var job = first.Start(session.Id);
            while (first.GetJob(job.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
            Assert.That(first.GetJob(job.Id).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            procedure = first.GetProcedures(new(session.Id)).Items.First();
            session = await first.RenameProcedureAsync(new(session.Id, procedure.Id, "persisted_answer", session.Revision));
            session = await first.EditProcedureSignatureAsync(
                new(session.Id, procedure.Id, "int persisted_answer(void)", session.Revision));
            output = first.ListOutputs(session.Id).First(item => item.Name.EndsWith(".c"));
            oldState = first.GetState();
        }
        if (changeInput) File.WriteAllBytes(input, [0]);
        await using var second = new SessionManager(runtime!, store);
        Assert.That(second.GetSession(session.Id), Is.EqualTo(session).Using<SessionInfo>((left, right) =>
            left.Id == right.Id && left.Revision == right.Revision));
        Assert.That(second.GetSession(session.Id).AnalysisOptions?.ExtractResources, Is.True);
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
            Assert.That(restored.Procedure.Signature, Is.EqualTo("int persisted_answer(void)"));
            Assert.That(restored.Source.Text, Does.Contain("persisted_answer"));
            Assert.That(restored.Source.Text, Does.Contain("int"));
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
            Assert.That(window.KeyBindings.Select(binding => binding.Gesture.ToString()),
                Does.Contain("Ctrl+O").And.Contain("Ctrl+F").And.Contain("F5"));
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            var project = model.ProjectNodes.Single(node => node.SessionId == model.SelectedSession!.Id);
            Assert.That(project.Children.Single(node => node.Kind == "Program").Children.Select(node => node.Kind),
                Does.Contain("Segments").And.Contain("Resources").And.Contain("Imports"));
            await model.ScanCommand.ExecuteAsync(null);
            Assert.That(model.Status, Does.StartWith("Scanned"), model.Status);
            Assert.That(model.Procedures.Count, Is.GreaterThan(0));
            model.SelectedProcedure = model.Procedures.First();
            Assert.That(model.OpenProcedureCommand.CanExecute(null), Is.True, "Forms shows intermediate code after scanning.");
            await model.NavigateProcedureCommand.ExecuteAsync(null);
            var scannedCode = model.OpenDocuments.OfType<CodeDocument>().Single();
            Assert.That(scannedCode.Stage, Is.EqualTo(AnalysisStage.Scanned));
            Assert.That(scannedCode.Listing.Any(line => line.Spans.Any(span => span.Style == "mnemonic" && span.Text == "mov")), Is.True);
            await model.DecompileCommand.ExecuteAsync(null);
            Assert.That(model.Status, Does.StartWith("Completed"), model.Status);
            Assert.That(model.Procedures.Count, Is.GreaterThan(0));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var views = window.GetVisualDescendants().OfType<CodeViewControl>().ToArray();
            Assert.That(views.Any(view => view.Lines?.Any(line => CodeViewControl.TextOf(line).Contains("return42.h"))
                == true && view.Lines.Any(line => line.Spans.Any(span => span.Style == "keyword"))), Is.True,
                "The docked document must render real, syntax-colored decompiler output.");
            model.SelectedProcedure = model.Procedures.First();
            await model.OpenProcedureCommand.ExecuteAsync(null);
            await model.DisassemblyCommand.ExecuteAsync(null);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<CodeViewControl>().Any(view =>
                view.Lines?.Any(line => CodeViewControl.TextOf(line).Contains("mov", StringComparison.Ordinal)) == true), Is.True);
            await model.MemoryCommand.ExecuteAsync(null);
            var memory = model.OpenDocuments.OfType<MemoryDocument>().Single();
            Assert.That(memory.Disassembly, Does.Contain("mov"));
            Assert.That(memory.Text, Does.Contain(model.SelectedProcedure!.Address));
            Assert.That(memory.Regions, Is.Not.Empty);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var hex = window.GetVisualDescendants().OfType<HexViewControl>().Single();
            Assert.That(hex.Rows!.SelectMany(row => row.Bytes).Take(2), Is.EqualTo(new byte[] { 0xB8, 0x2A }));
            Assert.That(hex.Bounds.Height, Is.GreaterThan(0));
            model.RenameText = "gui_answer";
            await model.RenameCommand.ExecuteAsync(null);
            Assert.That(model.Procedures.Select(procedure => procedure.Name), Does.Contain("gui_answer"), model.Status);
            model.SearchQuery = "hex:B82A000000C3";
            await model.SearchMemoryCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits, Is.Not.Empty, model.Status);
            model.SelectedSearchHit = model.SearchHits.First();
            await model.DisassemblyCommand.ExecuteAsync(null);
            await model.LoadCallGraphCommand.ExecuteAsync(null);
            Assert.That(model.CallGraphNodes.Select(node => node.ProcedureId), Does.Contain(model.SelectedProcedure!.Id));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<CallGraphControl>(), Is.Not.Empty,
                "Call graph must render as a navigable graph, not only text.");
            await model.LoadResourcesCommand.ExecuteAsync(null);
            Assert.That(model.Resources, Is.Not.Null);
            model.SignatureText = "int gui_answer(void)";
            await model.EditSignatureCommand.ExecuteAsync(null);
            Assert.That(model.SelectedProcedure!.Signature, Is.EqualTo(model.SignatureText));
        }
        finally { window.Close(); }
    }

    [Test]
    public async Task ProjectExportPreservesEditsAndProtectsReferencedInputs()
    {
        var session = await client.OpenBinaryAsync(binary);
        var completed = await client.WaitForJobAsync((await client.DecompileAsync(session.Id)).Id);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        session = await client.GetSessionAsync(session.Id);
        var procedure = (await client.GetProceduresAsync(session.Id)).Items.First();
        session = await client.RenameProcedureAsync(new(session.Id, procedure.Id, "exported_answer", session.Revision));
        session = await client.EditProcedureSignatureAsync(new(session.Id, procedure.Id, "int exported_answer(void)", session.Revision));
        var path = Path.Combine(directory, "exported.dcproject");
        var stale = Assert.ThrowsAsync<HostException>(() => client.SaveProjectAsync(new(session.Id, path, session.Revision - 1)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
        Assert.That(File.Exists(path), Is.False);
        var saved = await client.SaveProjectAsync(new(session.Id, path, session.Revision));
        Assert.That(saved.Revision, Is.EqualTo(session.Revision + 1));
        Assert.That((await client.GetSessionAsync(session.Id)).ProjectPath, Is.EqualTo(path));
        Assert.That(File.ReadAllText(path), Does.Contain("exported_answer").And.Contain("int exported_answer(void)"));
        var reopened = await client.OpenBinaryAsync(path);
        completed = await client.WaitForJobAsync((await client.DecompileAsync(reopened.Id)).Id);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        var restored = (await client.GetProceduresAsync(reopened.Id)).Items.Single(item => item.Name == "exported_answer");
        Assert.That((await client.GetProcedureAsync(new(reopened.Id, restored.Id))).Source.Text, Does.Contain("exported_answer"));
        var before = File.ReadAllText(path);
        var inUse = Assert.ThrowsAsync<HostException>(() => client.SaveProjectAsync(new(session.Id, null, saved.Revision)));
        Assert.That(inUse!.Code, Is.EqualTo("InputInUse"));
        Assert.That(File.ReadAllText(path), Is.EqualTo(before));
    }

    [Test]
    public async Task ImportsAreLoadedFromRealPeAndRevisionChecked()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var session = await client.OpenBinaryAsync(Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe"));
        var program = session.Programs.Single();
        var page = await client.GetImportsAsync(new(session.Id, program.Id, Count: 1, ExpectedRevision: session.Revision));
        Assert.That(page.Total, Is.GreaterThan(0));
        Assert.That(page.Items, Has.Count.EqualTo(1));
        Assert.That(page.Items[0].Name, Is.Not.Empty);
        Assert.That(page.Items[0].Address, Is.Not.Empty);
        var memory = await client.ReadMemoryAsync(new(session.Id, program.Id, page.Items[0].Address));
        Assert.That(memory.Bytes, Is.Not.Empty);
        if (page.NextOffset is { } offset)
        {
            var next = await client.GetImportsAsync(new(session.Id, program.Id, offset, Count: 1));
            Assert.That(next.Items[0].Address, Is.Not.EqualTo(page.Items[0].Address));
        }
        var stale = Assert.ThrowsAsync<HostException>(() =>
            client.GetImportsAsync(new(session.Id, program.Id, ExpectedRevision: session.Revision + 1)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
        var invalid = Assert.ThrowsAsync<HostException>(() =>
            client.GetImportsAsync(new(session.Id, program.Id, page.Total + 1)));
        Assert.That(invalid!.Code, Is.EqualTo("InvalidRange"));
    }

    [AvaloniaTest]
    public async Task MemoryWorkspaceNavigationIsLocalAndKeepsViewsSynchronized()
    {
        var window = new MainWindow();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary));
        window.DataContext = model;
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            var session = model.SelectedSession!;
            var program = model.SelectedProgram!;
            model.Address = "00400078";
            await model.MemoryCommand.ExecuteAsync(null);
            var document = model.OpenDocuments.OfType<MemoryDocument>().Single();
            var first = document.Address;
            Assert.That(document.Text, Does.Contain("B8 2A 00 00 00 C3"));
            Assert.That(document.Disassembly, Does.Contain("mov"));
            document.Address = "00400079";
            await document.GoCommand!.ExecuteAsync(null);
            var second = document.Address;
            Assert.That(document.Text, Does.Contain(second));
            Assert.That(document.Disassembly, Does.StartWith(second));
            await document.BackCommand!.ExecuteAsync(null);
            Assert.That(document.Address, Is.EqualTo(first));
            Assert.That(document.Text, Does.Contain("B8 2A 00 00 00 C3"));
            await document.ForwardCommand!.ExecuteAsync(null);
            Assert.That(document.Address, Is.EqualTo(second));
            var text = document.Text;
            document.Address = "not-an-address";
            await document.GoCommand.ExecuteAsync(null);
            Assert.That(model.Diagnostics.Last().Severity, Is.EqualTo("error"));
            Assert.That(document.Text, Is.EqualTo(text), "Failed navigation must retain the displayed page.");
            await document.BackCommand.ExecuteAsync(null);
            Assert.That(document.Address, Is.EqualTo(first), "Failed navigation must not create a history entry.");
            Assert.That((await client.GetSessionAsync(session.Id)).Revision, Is.EqualTo(session.Revision),
                "Navigation must not mutate shared project state.");
            document.Factory!.FloatDockable(document);
            Assert.That(model.OpenDocuments.OfType<MemoryDocument>().Single(), Is.SameAs(document));
            model.ResetLayoutCommand.Execute(null);
            Assert.That(model.OpenDocuments.OfType<MemoryDocument>().Single(), Is.SameAs(document));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var hex = window.GetVisualDescendants().OfType<HexViewControl>().Single();
            Assert.That(hex.Rows!.SelectMany(row => row.Bytes), Is.EqualTo(document.Bytes));
            Assert.That(window.GetVisualDescendants().OfType<ImageMapControl>().Single().Map?.Segments, Is.Not.Empty);
            Assert.That(window.GetVisualDescendants().OfType<VisualizerControl>().Single().Visualization?.Colors, Is.Not.Empty);
            var rows = (await client.ReadMemoryAsync(new(session.Id, program.Id, first, Count: 6))).Rows!;
            Assert.That(rows.Single().Address, Is.EqualTo(first));
            Assert.That(rows.Single().Bytes, Is.EqualTo(document.Bytes));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ProjectBrowserNavigatesPeResourcesAndImports()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path));
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        var programNode = model.ProjectNodes.Single(node => node.SessionId == model.SelectedSession!.Id).Children.Single(node => node.Kind == "Program");
        static IEnumerable<ProjectNode> Flatten(ProjectNode node) =>
            new[] { node }.Concat(node.Children.SelectMany(Flatten));
        var resource = Flatten(programNode).First(node => node.Kind == "Resource");
        Assert.That(programNode.Children.Single(node => node.Kind == "Resources").Children.Any(node => node.Kind == "ResourceGroup"), Is.True);
        var resources = programNode.Children.Single(node => node.Kind == "Resources");
        resources.Children.Clear();
        var more = new ProjectNode
        {
            Title = "Load more resources...", Kind = "MoreResources",
            SessionId = model.SelectedSession!.Id, ProgramId = model.SelectedProgram!.Id, Item = 0
        };
        resources.Children.Add(more);
        model.SelectedProjectNode = more;
        await model.OpenProjectNodeCommand.ExecuteAsync(null);
        Assert.That(resources.Children, Does.Not.Contain(more), model.Status);
        resource = Flatten(resources).First(node => node.Kind == "Resource");
        model.SelectedProjectNode = resource;
        await model.OpenProjectNodeCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.Any(document => document.Id.StartsWith("resource-", StringComparison.Ordinal) && document.Text.Length > 0), Is.True, model.Status);
        model.SelectedProjectNode = programNode.Children.Single(node => node.Kind == "Imports");
        await model.OpenProjectNodeCommand.ExecuteAsync(null);
        var imports = model.OpenDocuments.OfType<ImportsDocument>().Single();
        Assert.That(imports.Imports, Is.Not.Empty, model.Status);
        imports.SelectedImport = imports.Imports.First();
        await imports.NavigateCommand!.ExecuteAsync(null);
        var memory = model.OpenDocuments.OfType<MemoryDocument>().Single();
        Assert.That(memory.Address, Is.EqualTo(imports.SelectedImport.Address));
        Assert.That(memory.Text, Does.StartWith(imports.SelectedImport.Address));
    }

    [AvaloniaTest]
    public async Task ProjectBrowserAddsRemovesAndShowsPropertiesAcrossClients()
    {
        var added = Path.Combine(directory, $"browser-{Guid.NewGuid():N}.elf");
        File.Copy(binary, added);
        var chosen = binary;
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(chosen));
        using var second = new MainViewModel(new HostClient(connection), () => Task.FromResult<string?>(null));
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        await second.ConnectAsync();
        var id = model.SelectedSession!.Id;
        second.SelectedSession = second.Sessions.Single(session => session.Id == id);
        chosen = added;
        await model.AddBinaryCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession!.Programs, Has.Count.EqualTo(2), model.Status);
        await second.RefreshCommand.ExecuteAsync(null);
        Assert.That(second.Sessions.Single(session => session.Id == id).Programs, Has.Count.EqualTo(2));
        var root = model.ProjectNodes.Single(item => item.SessionId == id);
        var node = root.Children.Last(item => item.Kind == "Program");
        model.SelectedProjectNode = node;
        await model.ProjectPropertiesCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.Any(item => item.Text.Contains(added, StringComparison.Ordinal)), Is.True, model.Status);
        await model.RemoveProjectInputCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession!.Programs, Has.Count.EqualTo(1), model.Status);
        Assert.That(root.Children.Count(item => item.Kind == "Program"), Is.EqualTo(1));
        Assert.That(model.OpenDocuments.Where(item => item.SessionId == id), Is.Empty);
        await second.RefreshCommand.ExecuteAsync(null);
        Assert.That(second.Sessions.Single(session => session.Id == id).Programs, Has.Count.EqualTo(1));
        Assert.That(File.Exists(added), Is.True);
    }

    [AvaloniaTest]
    public async Task WorkspacePersistsRecentInputsAndFullDockLayout()
    {
        var settings = Path.Combine(directory, $"workspace-{Guid.NewGuid():N}.json");
        var raw = Path.Combine(directory, $"recent-{Guid.NewGuid():N}.raw");
        File.WriteAllBytes(raw, [0xB8, 42, 0, 0, 0, 0xC3]);
        var preferences = new WorkspacePreferences(settings);
        preferences.UpdateWindow("Light", 1024, 700, false);
        var oldTheme = global::Avalonia.Application.Current!.RequestedThemeVariant;
        var selected = binary;
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(selected),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")),
            preferences: preferences);
        var window = new MainWindow(preferences) { DataContext = model };
        window.Show();
        Guid sessionId;
        try
        {
            Assert.That(window.Width, Is.EqualTo(1024));
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            sessionId = model.SelectedSession!.Id;
            await model.MemoryCommand.ExecuteAsync(null);
            await model.DisassemblyCommand.ExecuteAsync(null);
            var disassembly = model.OpenDocuments.Single(document => document.Id.StartsWith("disassembly-", StringComparison.Ordinal));
            var content = (Dock.Model.Controls.IProportionalDock) model.Layout.VisibleDockables![0];
            var explorer = (Dock.Model.Controls.IToolDock) content.VisibleDockables![0];
            explorer.Proportion = 0.3;
            model.ShowToolCommand.Execute("Memory");
            model.ShowToolCommand.Execute("Search");
            disassembly.Factory!.FloatDockable(disassembly);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            model.ArrangeDocumentsCommand.Execute("Cascade");
            Assert.That(((Dock.Model.Controls.IDocumentDock) model.OpenDocuments.OfType<MemoryDocument>().Single().Owner!).LayoutMode,
                Is.EqualTo(Dock.Model.Core.DocumentLayoutMode.Mdi));
            selected = raw;
            await model.OpenRawCommand.ExecuteAsync(null);
            Assert.That(model.RecentInputs.Select(item => item.Path), Is.EqualTo(new[] { model.SelectedSession!.ProjectPath, model.Sessions.Single(s => s.Id == sessionId).ProjectPath }));
        }
        finally
        {
            window.Close();
            global::Avalonia.Application.Current!.RequestedThemeVariant = oldTheme;
        }
        var loaded = new WorkspacePreferences(settings);
        Assert.That(loaded.Data.Theme, Is.EqualTo("Light"));
        Assert.That(loaded.Data.Layout, Is.Not.Null);
        Assert.That(loaded.Data.Layout!.Windows, Has.Count.EqualTo(1));
        Assert.That(loaded.Data.RecentInputs[0].Path, Does.EndWith(".dcproject"));
        using var reopened = new MainViewModel(client, () => Task.FromResult<string?>(null), preferences: loaded);
        var restoredWindow = new MainWindow(loaded) { DataContext = reopened };
        restoredWindow.Show();
        try
        {
            await reopened.ConnectAsync();
            var restoredContent = (Dock.Model.Controls.IProportionalDock) reopened.Layout.VisibleDockables![0];
            var restoredExplorer = (Dock.Model.Controls.IToolDock) restoredContent.VisibleDockables![0];
            var savedExplorer = loaded.Data.Layout!.Content.Children![0];
            Assert.That(savedExplorer.Proportion, Is.GreaterThan(0.26), "The resized pane must be captured.");
            Assert.That(restoredExplorer.Proportion, Is.EqualTo(savedExplorer.Proportion).Within(0.02));
            Assert.That(restoredExplorer.ActiveDockable!.Id, Is.EqualTo("Memory"));
            var memory = reopened.OpenDocuments.OfType<MemoryDocument>().Single(document => document.SessionId == sessionId);
            Assert.That(memory.Text, Does.Contain("B8 2A 00 00 00 C3"), reopened.Activity);
            Assert.That(((Dock.Model.Controls.IDocumentDock) memory.Owner!).LayoutMode, Is.EqualTo(Dock.Model.Core.DocumentLayoutMode.Mdi));
            var floating = reopened.Layout.Windows!.Single();
            var floated = floating.Layout!.VisibleDockables!.SelectMany(Flatten).OfType<SourceDocument>().Single();
            Assert.That(floated.Id, Does.StartWith("disassembly-"));
            Assert.That(floated.Text, Does.Contain("mov"), reopened.Activity);
            reopened.CloseAllDocumentsCommand.Execute(null);
            Assert.That(reopened.OpenDocuments.Where(document => document.CanClose), Is.Empty);
            await reopened.OpenRecentCommand.ExecuteAsync(reopened.RecentInputs[0]);
            Assert.That(reopened.SelectedSession?.InputPath, Is.EqualTo(raw), reopened.Status);
            Assert.That(reopened.SelectedSession?.Programs.Single().Architecture, Is.EqualTo("x86-protected-32"));
        }
        finally { restoredWindow.Close(); }

        static IEnumerable<Dock.Model.Core.IDockable> Flatten(Dock.Model.Core.IDockable dockable) =>
            new[] { dockable }.Concat(dockable is Dock.Model.Core.IDock dock ? (dock.VisibleDockables ?? []).SelectMany(Flatten) : []);
    }

    private sealed class ScriptedDialogs : IWorkspaceDialogs
    {
        public Task<string?> SelectArchiveMemberAsync(string title, ArchiveItem[] entries) => Task.FromResult(ArchiveChoice(entries));
        public Func<ArchiveItem[], string?> ArchiveChoice { get; set; } = _ => null;
        public Task<SymbolSelection?> SelectSymbolsAsync(SymbolCatalog catalog, Func<string, Task<SymbolProvider[]>> inspect) =>
            Task.FromResult<SymbolSelection?>(null);
        public Task EditStructureAsync(Func<StructureDraft, Task<StructurePreview>> preview) => Task.CompletedTask;
        public Task EditSegmentAsync(MemoryRegionInfo? segment, string architecture, FormatCatalog catalog) => Task.CompletedTask;
        public Queue<string?> Files { get; } = new();
        public Queue<string?> Prompts { get; } = new();
        public ConfirmResult Confirm { get; set; } = ConfirmResult.No;
        public Func<ProgramProperties, ProgramPropertiesEdit?> Properties { get; set; } = _ => null;
        public Func<RegisterValues, IReadOnlyList<RegisterValue>?> Registers { get; set; } = _ => null;
        public (string, string, string?)? Assembler { get; set; }
        public HostInfo? About { get; private set; }
        public Func<ProcedureUser, Func<string, Task<SignatureCheck>>, Task<ProcedureEdit?>> Procedure { get; set; } =
            (_, _) => Task.FromResult<ProcedureEdit?>(null);
        public Func<IReadOnlyList<(string Value, string Title)>, string?> Choose { get; set; } = _ => null;
        public bool? Flag { get; set; }
        public string? Clipboard { get; private set; }
        public Task<ProcedureEdit?> EditProcedureAsync(ProcedureUser procedure, Func<string, Task<SignatureCheck>> checkSignature) =>
            Procedure(procedure, checkSignature);
        public DiagnosticFilter? Filter { get; set; }
        public Task<DiagnosticFilter?> FilterDiagnosticsAsync(DiagnosticFilter filter) => Task.FromResult(Filter);
        public Task<string?> ChooseAsync(string title, string label, IReadOnlyList<(string Value, string Title)> items, string? selected) =>
            Task.FromResult(Choose(items));
        public Task<bool?> AskFlagAsync(string title, string label, bool value) => Task.FromResult(Flag);
        public Task SetClipboardTextAsync(string text)
        {
            Clipboard = text;
            return Task.CompletedTask;
        }
        public Task<string?> ChooseOpenFileAsync(string title) => Task.FromResult(Files.Dequeue());
        public Task<string?> ChooseSaveFileAsync(string title, string extension, string suggestedName) => Task.FromResult(Files.Dequeue());
        public Task<string?> MarkTypeAsync(string hint, Func<string, Task<DeclarationCheck>> check) => Task.FromResult(Prompts.Dequeue());
        public Task<string?> PromptAsync(string title, string label, string initial) => Task.FromResult(Prompts.Dequeue());
        public List<DeclarationCheck> DeclarationChecks { get; } = [];
        public async Task<string?> EditDeclarationAsync(string hint, string? text, Func<string, Task<DeclarationCheck>> check)
        {
            var answer = Prompts.Dequeue();
            if (answer is not null) DeclarationChecks.Add(await check(answer));
            return answer;
        }
        public JumpTableEdit? JumpTable { get; set; }
        public Task<JumpTableEdit?> EditJumpTableAsync(JumpTableInfo info, DiagnosticTarget? hint,
            Func<string, int, int, string?, Task<JumpTableEntry[]>> preview) => Task.FromResult(JumpTable);
        public Task<string?> EditCommentAsync(string hint, string? text) => Task.FromResult(Prompts.Dequeue());
        public Queue<StringSearchOptions?> StringSearches { get; } = new();
        public IReadOnlyList<string> RecentSearchAreas { get; private set; } = [];
        public Task<StringSearchOptions?> FindStringsAsync(IReadOnlyList<string> recentAreas, IReadOnlyList<MemoryRegionInfo> segments,
            Func<string, Task<SearchAreaCheck>> checkArea)
        {
            RecentSearchAreas = recentAreas;
            return Task.FromResult(StringSearches.Dequeue());
        }
        public Task<ConfirmResult> ConfirmAsync(string title, string message) => Task.FromResult(Confirm);
        public Task<ProgramPropertiesEdit?> EditProgramPropertiesAsync(ProgramProperties properties, bool editable) =>
            Task.FromResult(Properties(properties));
        public Task<IReadOnlyList<RegisterValue>?> EditRegisterValuesAsync(string procedure, RegisterValues values) =>
            Task.FromResult(Registers(values));
        public Task<(string Path, string Architecture, string? LoadAddress)?> ChooseAssemblerFileAsync(AssemblerCatalog catalog) =>
            Task.FromResult(Assembler);
        public Task ShowAboutAsync(HostInfo host)
        {
            About = host;
            return Task.CompletedTask;
        }
    }

    [AvaloniaTest]
    public async Task ProjectBrowserProvidesFormsNodesCommandsAndProjectLifecycle()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var dialogs = new ScriptedDialogs();
        var projectPath = Path.Combine(directory, $"browser-{Guid.NewGuid():N}.dcproject");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            chooseProjectPath: _ => Task.FromResult<string?>(projectPath), dialogs: dialogs);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            Assert.That(model.WindowTitle, Is.EqualTo($"{Path.GetFileName(projectPath)} - Reko Decompiler"));
            Assert.That(File.Exists(projectPath), Is.True);
            Assert.That(model.ProjectNodes.Single(n => n.SessionId == model.SelectedSession!.Id).Title, Is.EqualTo(Path.GetFileName(projectPath)));
            dialogs.Properties = properties => new(properties.Platform, "Segment", ["shingle"], false, null);
            var programNode = model.ProjectNodes.Single(node => node.SessionId == model.SelectedSession!.Id).Children.Single(node => node.Kind == "Program");
            model.SelectedProjectNode = programNode;
            await model.EditProgramPropertiesCommand.ExecuteAsync(null);
            Assert.That((await client.GetProgramPropertiesAsync(new(model.SelectedSession!.Id, model.SelectedProgram!.Id))).Heuristics,
                Is.EqualTo(new[] { "shingle" }), model.Status);
            await model.DecompileCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Completed), model.Status);
            programNode = model.ProjectNodes.Single(node => node.SessionId == model.SelectedSession.Id).Children.Single(node => node.Kind == "Program");
            Assert.That(programNode.Children.Select(node => node.Kind),
                Is.SupersetOf(new[] { "Architecture", "Platform", "Segments", "Resources", "Imports", "CallGraph", "Outputs" }));
            var text = programNode.Children.Single(node => node.Kind == "Segments").Children.Single(node => node.Title.StartsWith(".text", StringComparison.Ordinal));
            text.IsExpanded = true;
            for (var i = 0; i < 200 && !text.Children.Any(node => node.Kind == "Procedure"); ++i) await Task.Delay(25);
            var procedureNode = text.Children.First(node => node.Kind == "Procedure");
            model.SelectedProjectNode = procedureNode;
            Assert.That(model.SelectedProcedure, Is.EqualTo(procedureNode.Item));
            await model.OpenProjectNodeCommand.ExecuteAsync(null);
            var procedure = (ProcedureInfo) procedureNode.Item!;
            Assert.That(model.OpenDocuments.OfType<CodeDocument>().Any(document => document.OpenedProcedure?.Id == procedure.Id), Is.True, model.Status);
            await model.ShowCallHierarchyCommand.ExecuteAsync(null);
            Assert.That(model.SelectedCallGraphNode?.ProcedureId, Is.EqualTo(procedure.Id), model.Status);
            dialogs.Prompts.Enqueue("browser_renamed");
            await model.RenameDialogCommand.ExecuteAsync(null);
            Assert.That((await client.GetProceduresAsync(model.SelectedSession!.Id)).Items.Single(item => item.Id == procedure.Id).Name,
                Is.EqualTo("browser_renamed"), model.Status);
            dialogs.Registers = _ => [new("ecx", "10")];
            model.SelectedProcedure = (await client.GetProceduresAsync(model.SelectedSession.Id)).Items.Single(item => item.Id == procedure.Id);
            await model.RegisterValuesCommand.ExecuteAsync(null);
            Assert.That((await client.GetRegisterValuesAsync(new(model.SelectedSession!.Id, procedure.Id))).Values.Single().Value, Is.EqualTo("10"), model.Status);
            var import = (await client.GetImportsAsync(new(model.SelectedSession.Id, model.SelectedProgram!.Id))).Items[0];
            model.Address = import.Address;
            await model.FindReferencesCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits, Is.Not.Empty, model.Status);
            await model.AboutCommand.ExecuteAsync(null);
            Assert.That(dialogs.About?.EngineVersion, Is.Not.Null.And.Not.Empty);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            model.ArrangeDocumentsCommand.Execute("TileVertical");
            var documents = (Dock.Model.Controls.IDocumentDock) model.OpenDocuments.OfType<CodeDocument>().First(document => document.OpenedProcedure?.Id == procedure.Id).Owner!;
            Assert.That(documents.LayoutMode, Is.EqualTo(Dock.Model.Core.DocumentLayoutMode.Mdi));
            Assert.That(model.OpenDocuments.Where(document => document.Owner == documents).Select(document => document.MdiBounds.Width).Distinct().Count(),
                Is.GreaterThanOrEqualTo(1));
            model.ArrangeDocumentsCommand.Execute("Tabbed");
            Assert.That(documents.LayoutMode, Is.EqualTo(Dock.Model.Core.DocumentLayoutMode.Tabbed));
            await model.SaveProjectCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.ProjectPath, Is.EqualTo(projectPath), model.Status);
            Assert.That(model.WindowTitle, Does.StartWith(Path.GetFileName(projectPath)));
            Assert.That(File.ReadAllText(projectPath), Does.Contain("browser_renamed"));
            var id = model.SelectedSession.Id;
            dialogs.Confirm = ConfirmResult.Cancel;
            await model.CloseProjectCommand.ExecuteAsync(null);
            Assert.That(model.Sessions.Any(session => session.Id == id), Is.True);
            dialogs.Confirm = ConfirmResult.No;
            await model.CloseProjectCommand.ExecuteAsync(null);
            Assert.That(model.Sessions.Any(session => session.Id == id), Is.False, model.Status);
            Assert.That(model.OpenDocuments.Any(document => document.SessionId == id), Is.False);
            Assert.That((await client.ListSessionsAsync()).Any(session => session.Id == id), Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task DiagnosticFiltersRetainRowsAndNavigateToCodeAndMemory()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var dialogs = new ScriptedDialogs();
        var preferences = Path.Combine(directory, "diagnostics.json");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            preferences: new WorkspacePreferences(preferences), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        await model.DecompileCommand.ExecuteAsync(null);
        var session = model.SelectedSession!;
        var report = await client.GetDiagnosticsAsync(new(session.Id));
        var hidden = await client.GetDiagnosticsAsync(new(session.Id, new(false, false, false)));
        Assert.That(hidden.Items, Is.Empty);
        Assert.That(report.Items, Is.Not.Empty, model.Status);
        Assert.That(model.Diagnostics, Is.EqualTo(report.Items));
        dialogs.Filter = new(false, false, false);
        await model.FilterDiagnosticsCommand.ExecuteAsync(null);
        Assert.That(model.Diagnostics, Is.Empty);
        Assert.That(new WorkspacePreferences(preferences).Data.DiagnosticFilter, Is.EqualTo(dialogs.Filter));
        dialogs.Filter = new();
        await model.FilterDiagnosticsCommand.ExecuteAsync(null);
        Assert.That(model.Diagnostics, Is.EqualTo(report.Items));
        var warning = report.Items.First(d => d.Target?.ProgramId == session.Programs[0].Id);
        model.SelectedDiagnostic = warning;
        await model.CopyDiagnosticsCommand.ExecuteAsync(null);
        Assert.That(dialogs.Clipboard, Does.Contain(warning.Message));
        await model.NavigateDiagnosticCommand.ExecuteAsync(null);
        Assert.That(model.Address, Is.EqualTo(warning.Target!.Address), model.Status);
        var procedure = model.Procedures.First();
        model.SelectedDiagnostic = new("warning", "test", procedure.Name,
            new(DiagnosticKind.Procedure, procedure.ProgramId, procedure.Address, procedure.Address, procedure.Id));
        await model.NavigateDiagnosticCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.OfType<CodeDocument>().Any(d => d.OpenedProcedure?.Id == procedure.Id), Is.True, model.Status);
        model.SelectedDiagnostic = new("warning", "test", procedure.Address,
            new(DiagnosticKind.Address, procedure.ProgramId, procedure.Address));
        await model.NavigateDiagnosticCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.OfType<MemoryDocument>().Single().Program.Id, Is.EqualTo(procedure.ProgramId), model.Status);
        model.SelectedDiagnostic = new("info", "test", "TypeAnalysis");
        Assert.That(model.NavigateDiagnosticCommand.CanExecute(null), Is.False);
    }

    [AvaloniaTest]
    public async Task ScriptDiagnosticsOpenTheFailingLineAndExposeConsoleOutput()
    {
        var dialogs = new ScriptedDialogs();
        var script = Path.Combine(directory, $"error-{Guid.NewGuid():N}.py");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        dialogs.Files.Enqueue(script);
        await model.NewScriptCommand.ExecuteAsync(null);
        var document = model.OpenDocuments.OfType<TextFileDocument>().Single(item => item.Path == script);
        document.Text = "def failed(program):\n    raise Exception('test failure')\nreko.on.program_scanned += failed\n";
        await document.SaveCommand!.ExecuteAsync(null);
        await model.DecompileCommand.ExecuteAsync(null);
        var report = await client.GetDiagnosticsAsync(new(model.SelectedSession!.Id));
        Assert.That(report.ConsoleOutput.Keys, Does.Contain("Scripting"), model.Status);
        model.ConsoleSource = "Scripting";
        Assert.That(model.ConsoleText, Does.Contain("test failure"), model.Status);
        var error = report.Items.First(d => d.Target?.Path == script);
        Assert.That(error.Target!.LineNumber, Is.EqualTo(2));
        model.SelectedDiagnostic = error;
        await model.NavigateDiagnosticCommand.ExecuteAsync(null);
        Assert.That(document.CaretIndex, Is.EqualTo(document.Text.IndexOf('\n') + 1), model.Status);
        Assert.That(document.IsEditable, Is.True);
        var frame = error.Target.Frames!.ToList().FindIndex(f => f.ProjectPath == script && f.LineNumber == 2);
        Assert.That(frame, Is.GreaterThanOrEqualTo(0));
        dialogs.Choose = items => items[frame].Value;
        document.CaretIndex = 0;
        await model.DiagnosticStackCommand.ExecuteAsync(null);
        Assert.That(document.CaretIndex, Is.EqualTo(document.Text.IndexOf('\n') + 1), model.Status);
        document.Text = "# repaired after failure";
        await document.SaveCommand!.ExecuteAsync(null);
        Assert.That(File.ReadAllText(script), Is.EqualTo(document.Text), model.Status);
        await model.RestartCommand.ExecuteAsync(null);
        await model.ScanCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Scanned), model.Status);
    }

    [AvaloniaTest]
    public async Task ScriptMenusAndExternalChangesAfterScanning()
    {
        var dialogs = new ScriptedDialogs();
        var script = Path.Combine(directory, $"live-{Guid.NewGuid():N}.py");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        await model.ScanCommand.ExecuteAsync(null);
        var session = model.SelectedSession!;
        Assert.That(model.NewScriptCommand.CanExecute(null), Is.True, model.Status);
        Assert.That(model.AddScriptCommand.CanExecute(null), Is.True);
        Assert.That(model.AddBinaryCommand.CanExecute(null), Is.False);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var fileMenu = window.FindControl<Menu>("CommandsMenu")!.Items.OfType<MenuItem>().First();
            foreach (var tag in new[] { "AddScript", "NewScript" })
            {
                var menu = fileMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, tag));
                Assert.That(menu.Command!.CanExecute(null), Is.True, tag);
                Assert.That(menu.IsEnabled, Is.True, tag);
            }
        }
        finally { window.Close(); }
        dialogs.Files.Enqueue(script);
        await model.NewScriptCommand.ExecuteAsync(null);
        var document = model.OpenDocuments.OfType<TextFileDocument>().Single();
        Assert.That(document.Text, Does.Contain("reko.on.program_scanned"));
        Assert.That(document.IsEditable, Is.True);
        var revision = model.SelectedSession!.Revision;
        var marker = Path.Combine(directory, $"callback-{Guid.NewGuid():N}.txt");
        var text = $"def done(program):\n    with open(r'{marker}', 'a') as f:\n        f.write('x')\nreko.on.program_decompiled += done\n";
        File.WriteAllText(script + ".tmp", text);
        File.Move(script + ".tmp", script, true);
        for (int i = 0; i < 150 && document.Text != text; i++) await Task.Delay(50);
        Assert.That(document.Text, Is.EqualTo(text), model.Status);
        Assert.That(model.SelectedSession!.Revision, Is.EqualTo(revision + 1));
        await model.DecompileCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Completed), model.Status);
        Assert.That(File.ReadAllText(marker), Is.EqualTo("x"));
        Assert.That(model.NewScriptCommand.CanExecute(null), Is.True);
        var scripts = model.ProjectNodes.Single(n => n.SessionId == session.Id).Children.Single(n => n.Kind == "ScriptFiles");
        model.SelectedProjectNode = scripts.Children.Single();
        Assert.That(model.RemoveProjectInputCommand.CanExecute(null), Is.True);
        await model.RemoveProjectInputCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.Contains(document), Is.False, model.Status);
        Assert.That(File.Exists(script), Is.True);
        dialogs.Files.Enqueue(script);
        await model.AddScriptCommand.ExecuteAsync(null);
        Assert.That(model.OpenDocuments.OfType<TextFileDocument>().Single().IsEditable, Is.True, model.Status);
        Assert.That((await client.GetSessionAsync(session.Id)).AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        Assert.That(File.ReadAllText(marker), Is.EqualTo("x"), "Adding a script must not replay completed events.");
        var reopened = model.OpenDocuments.OfType<TextFileDocument>().Single();
        reopened.Text = "# unsaved draft";
        var second = new HostClient(connection);
        var current = await second.ReadProjectFileAsync(new(session.Id, script));
        await second.WriteScriptAsync(new(session.Id, script, "# saved remotely", current.Revision));
        await model.RefreshCommand.ExecuteAsync(null);
        await reopened.SaveCommand!.ExecuteAsync(null);
        Assert.That(reopened.Text, Is.EqualTo("# unsaved draft"));
        Assert.That(reopened.IsDirty, Is.True);
        Assert.That(File.ReadAllText(script), Is.EqualTo("# saved remotely"));
    }

    [AvaloniaTest]
    public async Task ScriptDocumentsAreEditedThroughTheHost()
    {
        var dialogs = new ScriptedDialogs();
        var script = Path.Combine(directory, $"gui-{Guid.NewGuid():N}.py");
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        dialogs.Files.Enqueue(script);
        await model.NewScriptCommand.ExecuteAsync(null);
        var document = model.OpenDocuments.OfType<TextFileDocument>().Single(item => item.Path == script);
        Assert.That(document.IsEditable, Is.True, model.Status);
        Assert.That(document.SaveCommand!.CanExecute(null), Is.False);
        document.Text = "# edited in the modern workspace\n";
        Assert.That(document.IsDirty, Is.True);
        await document.SaveCommand.ExecuteAsync(null);
        Assert.That(File.ReadAllText(script), Is.EqualTo("# edited in the modern workspace\n"), model.Status);
        Assert.That(document.IsDirty, Is.False);
        var scripts = model.ProjectNodes.Single(node => node.SessionId == model.SelectedSession!.Id).Children.Single(node => node.Kind == "ScriptFiles");
        Assert.That(scripts.Children.Select(node => node.Item), Does.Contain(script));
    }

    [AvaloniaTest]
    public async Task JumpTableAndRemoteAnnotationsInUnscannedMemory()
    {
        var path = WriteJumpTableImage();
        var dialogs = new ScriptedDialogs();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenRawCommand.ExecuteAsync(null);
        await model.MemoryCommand.ExecuteAsync(null);
        var document = model.OpenDocuments.OfType<MemoryDocument>().Single();
        document.SelectedInstruction = document.Instructions.First();
        var session = model.SelectedSession!;
        var target = new AddressRequest(session.Id, document.Program.Id, document.SelectedInstruction.Address);
        var second = new HostClient(connection);
        await second.SetCommentAsync(new(session.Id, target.ProgramId, target.Address, "from MCP", session.Revision));
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.That(document.SelectedInstruction?.Annotation, Is.EqualTo("from MCP"), model.Status);
        Assert.That(document.JumpTableCommand!.CanExecute(null), Is.True);
        dialogs.JumpTable = new(new("00400010", "eax", 4, ["00400008", "00400009"]));
        await document.JumpTableCommand.ExecuteAsync(null);
        Assert.That((await second.GetJumpTableAsync(target)).Table?.IndexRegister, Is.EqualTo("eax"), model.Status);
        dialogs.JumpTable = new(Table: null);
        await document.JumpTableCommand.ExecuteAsync(null);
        Assert.That((await second.GetJumpTableAsync(target)).Table, Is.Null, model.Status);
        document.SelectedInstruction = document.Instructions.Last();
        Assert.That(document.JumpTableCommand.CanExecute(null), Is.False);
    }

    [AvaloniaTest]
    public async Task LargeRawImageUsesBoundedMemoryPagesAndHostRowAddresses()
    {
        var path = Path.Combine(directory, "large.raw");
        var bytes = new byte[4 * 1024 * 1024];
        Array.Fill(bytes, (byte)0x90);
        File.WriteAllBytes(path, bytes);
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")));
        await model.ConnectAsync();
        await model.OpenRawCommand.ExecuteAsync(null);
        await model.MemoryCommand.ExecuteAsync(null);
        var document = model.OpenDocuments.OfType<MemoryDocument>().Single();
        Assert.That(document.Bytes, Has.Length.EqualTo(1024), "The UI must not fetch the whole multi-megabyte image.");
        Assert.That(document.Text.Split(Environment.NewLine), Has.Length.EqualTo(64));
        var start = document.Address;
        await document.NextPageCommand!.ExecuteAsync(null);
        Assert.That(document.Address, Is.EqualTo("00400400"));
        Assert.That(document.Bytes, Has.Length.EqualTo(1024));
        Assert.That(document.Text, Does.StartWith("00400400").And.Contain("004007F0"));
        await document.BackCommand!.ExecuteAsync(null);
        Assert.That(document.Address, Is.EqualTo(start));
        Assert.That(model.OpenDocuments.OfType<MemoryDocument>().Count(), Is.EqualTo(1),
            "Paging must reuse the workspace rather than allocate a new document per address.");
    }

    [AvaloniaTest]
    public async Task CallHierarchyFollowsBothDirectionsAndKeepsLocalHistory()
    {
        var path = Path.Combine(directory, "hierarchy.raw");
        // A calls B twice and C once. B also calls C.
        File.WriteAllBytes(path, [
            0xE8, 11, 0, 0, 0, 0xE8, 6, 0, 0, 0, 0xE8, 7, 0, 0, 0, 0xC3,
            0xE8, 1, 0, 0, 0, 0xC3, 0xB8, 42, 0, 0, 0, 0xC3
        ]);
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenRawCommand.ExecuteAsync(null);
            await model.ScanCommand.ExecuteAsync(null);
            var session = model.SelectedSession!;
            var program = session.Programs.Single();
            var procedures = model.Procedures.OrderBy(p => p.Address).ToArray();
            Assert.That(procedures.Length, Is.EqualTo(3), model.Status);
            var (a, b, c) = (procedures[0], procedures[1], procedures[2]);
            var request = new CallHierarchyRequest(session.Id, program.Id, c.Id, Count: 1, ExpectedRevision: session.Revision);
            var first = await client.GetCallHierarchyAsync(request);
            var second = await client.GetCallHierarchyAsync(request with { CallerOffset = first.Callers.NextOffset!.Value });
            Assert.That(first.Callers.Total, Is.EqualTo(2));
            Assert.That(first.Callers.Items.Concat(second.Callers.Items).Select(x => x.ProcedureId), Is.EquivalentTo(new[] { a.Id, b.Id }));
            Assert.That(second.Callers.NextOffset, Is.Null);
            Assert.That(first.Callees.Items, Is.Empty);
            Assert.That(Assert.ThrowsAsync<HostException>(() => client.GetCallHierarchyAsync(request with { Count = 201 }))!.Code,
                Is.EqualTo("InvalidRange"));
            Assert.That(Assert.ThrowsAsync<HostException>(() => client.GetCallHierarchyAsync(request with { ProcedureId = Guid.NewGuid() }))!.Code,
                Is.EqualTo("UnknownProcedure"));

            model.SelectedProcedure = b;
            Assert.That(model.ShowCallHierarchyCommand.CanExecute(null), Is.True);
            await model.ShowCallHierarchyCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(b.Id), model.Status);
            Assert.That(model.Callers.Items.Single().Target.ProcedureId, Is.EqualTo(a.Id));
            Assert.That(model.Callees.Items.Single().Target.ProcedureId, Is.EqualTo(c.Id));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var lists = window.GetVisualDescendants().OfType<ListBox>().Where(l => l.DataContext is CallBranch).ToArray();
            Assert.That(lists, Has.Length.EqualTo(2));
            var callers = lists.Single(l => l.DataContext == model.Callers);
            callers.SelectedIndex = 0;
            Assert.That(callers.KeyBindings.Single().Command, Is.SameAs(model.Callers.NavigateCommand));
            await model.Callers.NavigateCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(a.Id), model.Status);
            Assert.That(model.Callees.Items.Count, Is.EqualTo(2), "Repeated calls should appear once.");
            Assert.That(model.Callees.Items.Single(item => item.Target.ProcedureId == b.Id).Visited, Is.True);
            Assert.That(model.Callees.Items.Single(item => item.Target.ProcedureId == c.Id).Visited, Is.False);
            await model.CallBackCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(b.Id));
            await model.CallForwardCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(a.Id));
            await model.CallBackCommand.ExecuteAsync(null);
            model.Callees.Selected = model.Callees.Items.Single();
            await model.Callees.NavigateCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(c.Id));
            Assert.That(model.CallForwardCommand.CanExecute(null), Is.False);
            await model.OpenFocusedCallCommand.ExecuteAsync(null);
            Assert.That(model.OpenDocuments.OfType<CodeDocument>().Single().OpenedProcedure?.Id, Is.EqualTo(c.Id));
            Assert.That((await client.GetSessionAsync(session.Id)).Revision, Is.EqualTo(session.Revision));
            await model.DecompileCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Revision, Is.EqualTo(model.SelectedSession!.Revision), model.Status);
            var updated = await client.RenameProcedureAsync(new(session.Id, c.Id, "new_leaf", model.SelectedSession.Revision));
            await model.RefreshCommand.ExecuteAsync(null);
            Assert.That(model.Hierarchy?.Focus.Name, Is.EqualTo("new_leaf"), model.Status);
            Assert.That(model.Hierarchy?.Revision, Is.EqualTo(updated.Revision));
            Assert.That(Assert.ThrowsAsync<HostException>(() => client.GetCallHierarchyAsync(request))!.Code, Is.EqualTo("StaleRevision"));
            await model.LoadCallGraphCommand.ExecuteAsync(null);
            Assert.That(model.ShowingHierarchy, Is.False);
            Assert.That(model.CallGraphNodes.Select(n => n.Name), Does.Contain("new_leaf"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ProcedureFilterSearchesAllPagesAndRejectsStaleRequests()
    {
        const int calleeCount = 210;
        var path = Path.Combine(directory, "many-procedures.raw");
        var callsLength = calleeCount * 5 + 1;
        var bytes = new byte[callsLength + calleeCount * 6];
        for (var index = 0; index < calleeCount; ++index)
        {
            var call = index * 5;
            var targetOffset = callsLength + index * 6;
            bytes[call] = 0xE8;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(call + 1), targetOffset - call - 5);
            bytes[targetOffset] = 0xB8;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(targetOffset + 1), index);
            bytes[targetOffset + 5] = 0xC3;
        }
        bytes[callsLength - 1] = 0xC3;
        File.WriteAllBytes(path, bytes);
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")));
        await model.ConnectAsync();
        await model.OpenRawCommand.ExecuteAsync(null);
        await model.DecompileCommand.ExecuteAsync(null);
        var session = model.SelectedSession!;
        var first = await client.CallAsync<ProcedurePage>("procedures.list", new ProcedureRequest(session.Id));
        Assert.That(first.Total, Is.GreaterThan(200), model.Status);
        Assert.That(first.Items, Has.Count.EqualTo(200));
        var tail = await client.CallAsync<ProcedurePage>("procedures.list",
            new ProcedureRequest(session.Id, first.NextOffset!.Value));
        var target = tail.Items.Last();
        model.SelectedProcedure = target;
        await model.ShowCallHierarchyCommand.ExecuteAsync(null);
        Assert.That(model.Hierarchy?.Focus.ProcedureId, Is.EqualTo(target.Id), model.Status);
        Assert.That(model.CallGraphNodes, Is.Empty, "Focusing an off-page procedure must not load the whole graph.");
        model.Callers.Selected = model.Callers.Items.Single();
        await model.Callers.NavigateCommand.ExecuteAsync(null);
        Assert.That(model.Callees.Items, Has.Count.EqualTo(200));
        Assert.That(model.Callees.HasMore, Is.True);
        await model.Callees.MoreCommand.ExecuteAsync(null);
        Assert.That(model.Callees.Items.Select(link => link.Target.ProcedureId).Distinct().Count(), Is.EqualTo(calleeCount));
        Assert.That(model.Callees.HasMore, Is.False);
        var filter = target.Name.ToUpperInvariant();
        var matched = await client.CallAsync<ProcedurePage>("procedures.list",
            new ProcedureRequest(session.Id, Filter: filter));
        Assert.That(matched.Items.Select(item => item.Id), Does.Contain(target.Id));
        var byAddress = await client.CallAsync<ProcedurePage>("procedures.list",
            new ProcedureRequest(session.Id, Filter: target.Address.ToLowerInvariant()));
        Assert.That(byAddress.Items.Select(item => item.Id), Does.Contain(target.Id));
        var invalid = Assert.ThrowsAsync<HostException>(() => client.CallAsync<ProcedurePage>(
            "procedures.list", new ProcedureRequest(session.Id, Filter: new string('a', 257))));
        Assert.That(invalid!.Code, Is.EqualTo("InvalidQuery"));
        var stale = Assert.ThrowsAsync<HostException>(() => client.GetProceduresAsync(
            new ProcedureRequest(session.Id, ExpectedRevision: session.Revision - 1, Filter: filter)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));

        model.ProcedureFilter = "no-such-procedure";
        model.ProcedureFilter = filter;
        await WaitUntilAsync(() => model.FilteredProcedures.Any(item => item.Id == target.Id));
        Assert.That(model.FilteredProcedures.All(item => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || item.Address.Contains(filter, StringComparison.OrdinalIgnoreCase)), Is.True);
        model.ProcedureFilter = "0040";
        await WaitUntilAsync(() => model.FilteredProcedures.Count == 200);
        Assert.That(model.MoreProceduresCommand.CanExecute(null), Is.True);
        await model.MoreProceduresCommand.ExecuteAsync(null);
        Assert.That(model.FilteredProcedures.Select(item => item.Id), Does.Contain(target.Id));
        model.ProcedureFilter = "not-a-match";
        await WaitUntilAsync(() => model.ProcedureSummary == "0 / 0 procedures");
        Assert.That(model.FilteredProcedures, Is.Empty);
        Assert.That(model.MoreProceduresCommand.CanExecute(null), Is.False);
        Assert.That((await client.GetSessionAsync(session.Id)).Revision, Is.EqualTo(session.Revision));
        model.ProcedureFilter = filter;
        var other = await client.OpenBinaryAsync(binary);
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedSession = model.Sessions.Single(item => item.Id == other.Id);
        await Task.Delay(500);
        Assert.That(model.FilteredProcedures, Is.Empty, "A pending query must not leak into another session.");
    }

    [AvaloniaTest]
    public async Task SearchNavigationMovesAcrossPagesWithoutMixingQueries()
    {
        var path = Path.Combine(directory, "search-navigation.raw");
        var bytes = Enumerable.Repeat((byte)0x90, 150).Append((byte)0xC3).ToArray();
        File.WriteAllBytes(path, bytes);
        var window = new MainWindow();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            _ => Task.FromResult<RawImageOptions?>(new("x86-protected-32", "elf-neutral", "00400000", "00400000")));
        window.DataContext = model;
        window.Show();
        try
        {
            Assert.That(window.KeyBindings.Select(binding => binding.Gesture.ToString()), Does.Contain("F8").And.Contain("Shift+F8"));
            await model.ConnectAsync();
            await model.OpenRawCommand.ExecuteAsync(null);
            model.SearchQuery = "hex:90";
            await model.SearchMemoryCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits, Has.Count.EqualTo(100));
            await model.NextSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSearchHit, Is.EqualTo(model.SearchHits[0]));
            model.SelectedSearchHit = model.SearchHits[99];
            await model.NextSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits, Has.Count.EqualTo(150));
            Assert.That(model.SelectedSearchHit, Is.EqualTo(model.SearchHits[100]));
            await model.PreviousSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSearchHit, Is.EqualTo(model.SearchHits[99]));
            model.SearchQuery = "hex:C3";
            Assert.That(model.SearchHits, Is.Empty);
            Assert.That(model.NextSearchResultCommand.CanExecute(null), Is.False);
            await model.SearchMemoryCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits, Has.Count.EqualTo(1));
            await model.NextSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSearchHit!.Address, Is.EqualTo("00400096"));
            await model.NextSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.Status, Is.EqualTo("No more search results."));
        }
        finally { window.Close(); }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
        Assert.That(condition(), Is.True, "Timed out waiting for the procedure list.");
    }

    private static async Task<JobInfo> WaitAsync(SessionManager manager, JobInfo job)
    {
        while (manager.GetJob(job.Id).State is JobState.Queued or JobState.Running) await Task.Delay(10);
        return manager.GetJob(job.Id);
    }

    [Test]
    public async Task ClosingSessionRemovesItForAllClientsAndAfterRestart()
    {
        var store = Path.Combine(directory, $"close-{Guid.NewGuid():N}");
        SessionInfo session;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            var before = first.GetState();
            var stale = Assert.ThrowsAsync<RequestException>(() => first.CloseSessionAsync(new(session.Id, session.Revision + 1)));
            Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
            var job = first.Start(session.Id);
            Assert.That((await WaitAsync(first, job)).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            await first.CloseSessionAsync(new(session.Id, session.Revision));
            Assert.That(first.ListSessions().Select(item => item.Id), Does.Not.Contain(session.Id));
            Assert.That(Directory.Exists(Path.Combine(store, session.Id.ToString("N"))), Is.False);
            Assert.Throws<RequestException>(() => first.GetJob(job.Id));
            var changes = await first.GetChangesAsync(new(before.InstanceId, before.Sequence, WaitMilliseconds: 0), CancellationToken.None);
            Assert.That(changes.Changes.Any(change => change.SessionId == session.Id && change.Kind == "SessionClosed"), Is.True);
        }
        Assert.That(File.Exists(binary), Is.True, "Closing must never delete inputs.");
        await using var restored = new SessionManager(runtime!, store);
        Assert.That(restored.ListSessions(), Is.Empty);
    }

    [Test]
    public async Task SaveInPlaceRebasesProjectEditsAndSurvivesRestart()
    {
        var store = Path.Combine(directory, $"in-place-{Guid.NewGuid():N}");
        var projectPath = Path.Combine(directory, $"in-place-{Guid.NewGuid():N}.dcproject");
        var metadata = Path.Combine(directory, $"in-place-{Guid.NewGuid():N}.xml");
        File.WriteAllText(metadata, "<?xml version=\"1.0\"?><library xmlns=\"http://schemata.jklnet.org/Decompiler\" />");
        Guid projectId;
        await using (var first = new SessionManager(runtime!, store))
        {
            var session = await first.OpenAsync(binary);
            Assert.That(File.Exists(session.ProjectPath), Is.True);
            Assert.That(session.ProjectPath, Does.StartWith(Path.Combine(directory, "Projects")));
            await first.SaveProjectAsync(new(session.Id, projectPath, session.Revision));
            Assert.That(first.GetSession(session.Id).ProjectPath, Is.EqualTo(projectPath));
            var project = await first.OpenAsync(projectPath);
            Assert.That(project.ProjectPath, Is.EqualTo(projectPath));
            project = await first.EditProjectInputAsync(new(project.Id, ProjectInputKind.Metadata, metadata, true, project.Revision));
            var shared = Assert.ThrowsAsync<RequestException>(() =>
                first.SaveProjectAsync(new(session.Id, null, first.GetSession(session.Id).Revision)));
            Assert.That(shared!.Code, Is.EqualTo("InputInUse"), "Another session's input must not be overwritten.");
            var saved = await first.SaveProjectAsync(new(project.Id, null, project.Revision));
            Assert.That(saved.Path, Is.EqualTo(projectPath));
            Assert.That(File.ReadAllText(projectPath), Does.Contain(Path.GetFileName(metadata)));
            projectId = project.Id;
        }
        await using var restored = new SessionManager(runtime!, store);
        var details = await restored.GetProjectDetailsAsync(new(projectId));
        Assert.That(details.MetadataFiles, Is.EqualTo(new[] { metadata }), "Saved edits must not be replayed a second time.");
    }

    [Test]
    public async Task ScriptChangesAfterDecompilationSurviveRestoreAndProjectSave()
    {
        var store = Path.Combine(directory, $"scripts-{Guid.NewGuid():N}");
        var script = Path.Combine(directory, $"added-{Guid.NewGuid():N}.py");
        var project = script + ".dcproject";
        SessionInfo session;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            Assert.That((await WaitAsync(first, first.Start(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            session = await first.CreateScriptAsync(new(session.Id, script, session.Revision));
            session = await first.WriteScriptAsync(new(session.Id, script, "# saved", session.Revision));
            session = await first.SetOnLoadScriptAsync(new(session.Id, session.Programs.Single().Id, false, "msg \"hello\"", session.Revision));
            await first.SaveProjectAsync(new(session.Id, project, session.Revision));
        }
        await using var restored = new SessionManager(runtime!, store);
        Assert.That(restored.GetSession(session.Id).AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        var reopened = await restored.OpenAsync(project);
        foreach (var target in new[] { session, reopened })
        {
            var details = await restored.GetProjectDetailsAsync(new(target.Id));
            Assert.That(details.ScriptFiles, Is.EqualTo(new[] { script }));
            var properties = await restored.GetProgramPropertiesAsync(new(target.Id, target.Programs.Single().Id));
            Assert.That(properties.OnLoadScript, Is.EqualTo("msg \"hello\""));
            Assert.That(properties.OnLoadScriptEnabled, Is.False);
        }
    }

    [Test]
    public async Task ScriptsAreCreatedEditedAndRemovedWithoutReevaluation()
    {
        var store = Path.Combine(directory, $"scripts-{Guid.NewGuid():N}");
        var script = Path.Combine(directory, $"new-{Guid.NewGuid():N}.py");
        var marker = Path.Combine(directory, $"marker-{Guid.NewGuid():N}.txt");
        await using var manager = new SessionManager(runtime!, store);
        var session = await manager.OpenAsync(binary);
        var invalid = Assert.ThrowsAsync<RequestException>(() =>
            manager.CreateScriptAsync(new(session.Id, Path.ChangeExtension(script, ".txt"), session.Revision)));
        Assert.That(invalid!.Code, Is.EqualTo("InvalidPath"));
        session = await manager.CreateScriptAsync(new(session.Id, script, session.Revision));
        Assert.That(File.Exists(script), Is.True);
        Assert.That((await manager.GetProjectDetailsAsync(new(session.Id))).ScriptFiles, Is.EqualTo(new[] { script }));
        var template = await manager.ReadProjectFileAsync(new(session.Id, script));
        Assert.That(template.Text, Is.EqualTo(File.ReadAllText(script)));
        var outside = Assert.ThrowsAsync<RequestException>(() => manager.ReadProjectFileAsync(new(session.Id, binary)));
        Assert.That(outside!.Code, Is.EqualTo("UnknownProjectInput"));
        session = await manager.WriteScriptAsync(new(session.Id, script,
            $"open(r'{marker}', 'a').write('x')\n", session.Revision));
        Assert.That(File.ReadAllText(script), Does.Contain(marker));
        Assert.That(File.Exists(marker), Is.True, "The edited script must be evaluated by the rebuilt project.");
        File.Delete(marker);
        session = await manager.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, false, session.Revision));
        Assert.That(File.Exists(marker), Is.False, "A removed script must not be evaluated again.");
        Assert.That(File.Exists(script), Is.True, "Removing a script must not delete it.");
        session = await manager.EditProjectInputAsync(new(session.Id, ProjectInputKind.Script, script, true, session.Revision));
        File.Delete(marker);
        Assert.That((await WaitAsync(manager, manager.Start(session.Id))).State, Is.EqualTo(JobState.Completed));
        session = manager.GetSession(session.Id);
        var rejected = Assert.ThrowsAsync<RequestException>(() =>
            manager.WriteScriptAsync(new(session.Id, script, "def broken(:", session.Revision)));
        Assert.That(rejected!.Code, Is.EqualTo("ScriptError"));
        Assert.That(File.ReadAllText(script), Does.Contain(marker));
        var updated = await manager.WriteScriptAsync(new(session.Id, script, "pass\n", session.Revision));
        Assert.That(updated.AnalysisStage, Is.EqualTo(AnalysisStage.Completed));
        Assert.That(updated.JobId, Is.EqualTo(session.JobId));
        Assert.That(File.Exists(marker), Is.False);
        var stale = Assert.ThrowsAsync<RequestException>(() => manager.WriteScriptAsync(new(session.Id, script, "stale", session.Revision)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
        Assert.That(File.ReadAllText(script), Is.EqualTo("pass\n"));
    }

    [Test]
    public async Task ProcessorOptionsControlDecodingAndSurviveSessionAndProjectReload()
    {
        const string address = "0C00:0100";
        var store = Path.Combine(directory, $"processor-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, $"processor-{Guid.NewGuid():N}.raw");
        var project = path + ".dcproject";
        File.WriteAllBytes(path, [0xCD, 0x39, 0x5E, 0xEA, 0xC3]);
        SessionInfo session;
        Guid program;
        await using (var host = new SessionManager(runtime!, store))
        {
            session = await host.OpenAsync(new OpenBinaryRequest(path, new("x86-real-16", "ms-dos", address, address,
                new Dictionary<string, string> { ["Emulate8087"] = "false" })));
            program = session.Programs.Single().Id;
            var before = await host.GetDisassemblyAsync(new(session.Id, program, address, 1));
            Assert.That(before.Items[0].Text, Does.Contain("int"));
            var properties = await host.GetProgramPropertiesAsync(new(session.Id, program));
            SetProgramPropertiesRequest Set(string value) => new(session.Id, program, properties.Platform, null, [], false, null,
                properties.Revision, new Dictionary<string, string> { ["Emulate8087"] = value });
            var invalid = Assert.ThrowsAsync<RequestException>(() => host.SetProgramPropertiesAsync(Set("invalid")));
            Assert.That(invalid!.Code, Is.EqualTo("InvalidProgramProperties"));
            session = await host.SetProgramPropertiesAsync(Set("true"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => host.SetProgramPropertiesAsync(Set("false")))!.Code, Is.EqualTo("StaleRevision"));
            var after = await host.GetDisassemblyAsync(new(session.Id, program, address, 2));
            Assert.That(after.Items[1].Text, Does.Contain("fstp"));
            await host.SaveProjectAsync(new(session.Id, project, session.Revision));
        }
        await using var restored = new SessionManager(runtime!, store);
        Assert.That((await restored.GetProgramPropertiesAsync(new(session.Id, program))).ProcessorOptions!["Emulate8087"], Is.EqualTo("true"));
        var reopened = await restored.OpenAsync(project);
        Assert.That((await restored.GetProgramPropertiesAsync(new(reopened.Id, reopened.Programs.Single().Id))).ProcessorOptions!["Emulate8087"], Is.EqualTo("true"));
    }

    [Test]
    public async Task PlatformChoicesAreValidatedAndSavedInTheProject()
    {
        var path = Path.Combine(directory, $"platform-{Guid.NewGuid():N}.raw");
        File.WriteAllBytes(path, [0x4E, 0x75]);
        var catalog = await client.GetFormatsAsync();
        Assert.That(catalog.PlatformSettings!["amigaOS"].Single().Choices.Select(c => c.Value), Does.Contain("34"));
        var session = await client.OpenRawAsync(path, new("m68k", "amigaOS", "00001000", "00001000",
            PlatformOptions: new Dictionary<string, string> { ["Kickstart"] = "33" }));
        var id = session.Programs.Single().Id;
        var properties = await client.GetProgramPropertiesAsync(new(session.Id, id));
        Assert.That(properties.PlatformOptions!["Kickstart"], Is.EqualTo("33"));
        SetProgramPropertiesRequest Set(string value) => new(session.Id, id, properties.Platform, null, [], false, null,
            properties.Revision, PlatformOptions: new Dictionary<string, string> { ["Kickstart"] = value });
        Assert.That(Assert.ThrowsAsync<HostException>(() => client.SetProgramPropertiesAsync(Set("99")))!.Code, Is.EqualTo("InvalidProgramProperties"));
        session = await client.SetProgramPropertiesAsync(Set("34"));
        await client.SaveProjectAsync(new(session.Id, path + ".dcproject", session.Revision));
        var reopened = await client.OpenBinaryAsync(path + ".dcproject");
        Assert.That((await client.GetProgramPropertiesAsync(new(reopened.Id, reopened.Programs.Single().Id))).PlatformOptions!["Kickstart"], Is.EqualTo("34"));
    }

    [Test]
    public async Task ProgramPropertiesArePersistedSavedAndLockedAfterAnalysis()
    {
        var store = Path.Combine(directory, $"properties-{Guid.NewGuid():N}");
        var projectPath = Path.Combine(directory, $"properties-{Guid.NewGuid():N}.dcproject");
        SessionInfo session;
        Guid programId;
        string platform;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            programId = session.Programs.Single().Id;
            var properties = await first.GetProgramPropertiesAsync(new(session.Id, programId));
            Assert.That(properties.AvailableHeuristics.Select(item => item.Id), Does.Contain("shingle").And.Contain("calls-respect-abi"));
            Assert.That(properties.AvailablePlatforms, Does.Contain(properties.Platform));
            var invalid = Assert.ThrowsAsync<RequestException>(() => first.SetProgramPropertiesAsync(new(session.Id, programId,
                properties.Platform, null, ["not-a-heuristic"], false, null, session.Revision)));
            Assert.That(invalid!.Code, Is.EqualTo("InvalidProgramProperties"));
            var unknown = Assert.ThrowsAsync<RequestException>(() => first.SetProgramPropertiesAsync(new(session.Id, programId,
                "not-a-platform", null, [], false, null, session.Revision)));
            Assert.That(unknown!.Code, Is.EqualTo("UnknownPlatform"));
            platform = properties.Platform == "win64" ? "elf-neutral" : "win64";
            session = await first.SetProgramPropertiesAsync(new(session.Id, programId, platform, "Segment",
                ["shingle", "calls-respect-abi"], true, "msg \"loaded\"", session.Revision));
            Assert.That(session.Programs.Single().Id, Is.EqualTo(programId));
        }
        await using var restored = new SessionManager(runtime!, store);
        var reloaded = await restored.GetProgramPropertiesAsync(new(session.Id, programId));
        Assert.That(reloaded.Platform, Is.EqualTo(platform));
        Assert.That(reloaded.OutputFilePolicy, Is.EqualTo("Segment"));
        Assert.That(reloaded.Heuristics, Is.EqualTo(new[] { "calls-respect-abi", "shingle" }));
        Assert.That(reloaded.OnLoadScriptEnabled, Is.True);
        Assert.That(reloaded.OnLoadScript, Is.EqualTo("msg \"loaded\""));
        Assert.That((await WaitAsync(restored, restored.Start(session.Id))).State, Is.EqualTo(JobState.Completed),
            restored.GetJob(restored.GetSession(session.Id).JobId!.Value).Error);
        session = restored.GetSession(session.Id);
        var locked = Assert.ThrowsAsync<RequestException>(() => restored.SetProgramPropertiesAsync(new(session.Id, programId,
            platform, null, [], false, null, session.Revision)));
        Assert.That(locked!.Code, Is.EqualTo("AnalysisStarted"));
        await restored.SaveProjectAsync(new(session.Id, projectPath, session.Revision));
        Assert.That(File.ReadAllText(projectPath), Does.Contain("shingle").And.Contain(platform));
    }

    [Test]
    public async Task BrowserQueriesSegmentsGlobalsReferencesRegisterValuesAndSymbols()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var session = await client.OpenBinaryAsync(Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe"));
        var program = session.Programs.Single();
        var completed = await client.WaitForJobAsync((await client.DecompileAsync(session.Id)).Id);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        session = await client.GetSessionAsync(session.Id);
        var segments = await client.GetSegmentsAsync(new(session.Id, program.Id));
        var text = segments.Single(segment => segment.Region.Name == ".text");
        Assert.That(text.ProcedureCount, Is.GreaterThan(0));
        var procedures = await client.GetSegmentProceduresAsync(new(session.Id, program.Id, text.Region.Address, Count: 1,
            ExpectedRevision: session.Revision));
        Assert.That(procedures.Total, Is.EqualTo(text.ProcedureCount));
        Assert.That(procedures.Items, Has.Count.EqualTo(1));
        var all = await client.GetProceduresAsync(session.Id);
        Assert.That(all.Items.Select(item => item.Id), Does.Contain(procedures.Items[0].Id));
        CallTarget? external = null;
        foreach (var caller in all.Items)
        {
            var calls = await client.GetCallHierarchyAsync(new(session.Id, program.Id, caller.Id, ExpectedRevision: session.Revision));
            external = calls.Callees.Items.FirstOrDefault(target => target.ProcedureId is null);
            if (external is null) continue;
            var incoming = await client.GetCallHierarchyAsync(new(session.Id, program.Id, ExternalName: external.Name,
                ExpectedRevision: session.Revision));
            Assert.That(incoming.Focus, Is.EqualTo(external));
            Assert.That(incoming.Callers.Items.Select(item => item.ProcedureId), Does.Contain(caller.Id));
            Assert.That(incoming.Callees.Total, Is.Zero);
            break;
        }
        Assert.That(external, Is.Not.Null, "The PE sample should reference external procedures.");
        foreach (var segment in segments.Where(segment => segment.GlobalCount > 0))
        {
            var globals = await client.GetGlobalsAsync(new(session.Id, program.Id, segment.Region.Address));
            Assert.That(globals.Total, Is.EqualTo(segment.GlobalCount));
            Assert.That(globals.Items.All(item => item.Type.Length > 0), Is.True);
        }
        var import = (await client.GetImportsAsync(new(session.Id, program.Id))).Items[0];
        var references = await client.FindReferencesAsync(new(session.Id, program.Id, import.Address));
        Assert.That(references.Total, Is.GreaterThan(0), "Code calling through the import slot must be found.");
        Assert.That(references.Items[0].Preview, Is.Not.Empty);

        var procedure = procedures.Items[0];
        var values = await client.GetRegisterValuesAsync(new(session.Id, procedure.Id));
        Assert.That(values.Registers, Does.Contain("ecx"));
        var unknown = Assert.ThrowsAsync<HostException>(() => client.SetRegisterValuesAsync(
            new(session.Id, procedure.Id, [new("not_a_register", "1")], values.Revision)));
        Assert.That(unknown!.Code, Is.EqualTo("InvalidRegisterValues"));
        var badValue = Assert.ThrowsAsync<HostException>(() => client.SetRegisterValuesAsync(
            new(session.Id, procedure.Id, [new("ecx", "zz")], values.Revision)));
        Assert.That(badValue!.Code, Is.EqualTo("InvalidRegisterValues"));
        session = await client.SetRegisterValuesAsync(new(session.Id, procedure.Id, [new("ecx", "2A"), new("edx", "*")], values.Revision));
        var updated = await client.GetRegisterValuesAsync(new(session.Id, procedure.Id));
        Assert.That(updated.Values, Is.EqualTo(new RegisterValue[] { new("ecx", "2A"), new("edx", "*") }));
        var projectPath = Path.Combine(directory, $"assume-{Guid.NewGuid():N}.dcproject");
        await client.SaveProjectAsync(new(session.Id, projectPath, session.Revision));
        Assert.That(File.ReadAllText(projectPath), Does.Contain("ecx").And.Contain("2A"));

        var symbols = Assert.ThrowsAsync<HostException>(() => client.LoadSymbolsAsync(new(session.Id, program.Id, binary)));
        Assert.That(symbols!.Code, Is.EqualTo("NoSymbolSource"));
    }

    [Test]
    public async Task LegacyAssemblerReferencesCanBeSavedAndRemovedWithoutDeletingSource()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "legacy assembly")).FullName;
        var path = Path.Combine(folder, "two.dcproject");
        var first = Path.Combine(folder, "first.asm");
        var second = Path.Combine(folder, "second.asm");
        var raw = Path.Combine(folder, "middle.raw");
        File.WriteAllBytes(raw, [0xC3]);
        File.WriteAllText(first, "\t.i86\n\tret\n");
        File.WriteAllText(second, "\t.i86\n\tdec cx\n\tret\n");
        File.WriteAllText(path, """
            <?xml version="1.0"?>
            <project xmlns="http://schemata.jklnet.org/Reko/v5">
              <arch>x86-real-16</arch>
              <platform>ms-dos</platform>
              <input>
                <location>middle.raw</location>
                <user>
                  <loader>raw</loader>
                  <processor name="x86-real-16" />
                  <platform name="ms-dos" />
                  <address>0C00:0100</address>
                </user>
              </input>
              <asm beforeInput="0"><filename>first.asm</filename><assembler>x86-real-16</assembler></asm>
              <asm><filename>second.asm</filename><assembler>x86-real-16</assembler></asm>
            </project>
            """);
        var session = await client.OpenBinaryAsync(path);
        var order = new[] { "first.asm", "middle.raw", "second.asm" };
        Assert.That(session.Programs.Select(p => p.Name), Is.EqualTo(order));
        var saved = await client.SaveProjectAsync(new(session.Id, null, session.Revision));
        await client.CloseSessionAsync(new(session.Id, saved.Revision));
        session = await client.OpenBinaryAsync(saved.Path);
        Assert.That(session.Programs.Select(p => p.Name), Is.EqualTo(order));
        var survivor = session.Programs[2].Id;
        session = await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, raw, false, session.Revision));
        Assert.That(session.Programs.Select(p => p.Name), Is.EqualTo(new[] { "first.asm", "second.asm" }));
        session = await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Binary, first, false, session.Revision));
        Assert.That(session.Programs.Single().Id, Is.EqualTo(survivor));
        await client.SaveProjectAsync(new(session.Id, null, session.Revision));
        Assert.That(File.Exists(first), Is.True);
        var reopened = await client.OpenBinaryAsync(path);
        Assert.That(reopened.Programs.Single().Name, Is.EqualTo("second.asm"));
    }

    [AvaloniaTest]
    public async Task AssemblerWorkspaceEnablesSaveAsSaveAndClosePrompt()
    {
        var path = Path.Combine(directory, "workspace assembler.dcproject");
        var source = Path.Combine(directory, "workspace source.asm");
        File.WriteAllText(source, "\t.i86\n\tret\n");
        var dialogs = new ScriptedDialogs { Assembler = (source, "x86-real-16", "0800:0100") };
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path),
            chooseProjectPath: _ => Task.FromResult<string?>(path), dialogs: dialogs);
        await model.ConnectAsync();
        await model.OpenAssemblerCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession!.IsAssembled, Is.True, model.Status);
        Assert.That(model.SaveProjectAsCommand.CanExecute(null), Is.True);
        await model.SaveProjectAsCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession.ProjectPath, Is.EqualTo(path), model.Status);
        Assert.That(model.SaveProjectCommand.CanExecute(null), Is.True);
        await model.SaveProjectCommand.ExecuteAsync(null);
        var id = model.SelectedSession.Id;
        dialogs.Confirm = ConfirmResult.Cancel;
        await model.CloseProjectCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession?.Id, Is.EqualTo(id));
        dialogs.Confirm = ConfirmResult.Yes;
        await model.CloseProjectCommand.ExecuteAsync(null);
        Assert.That(model.Sessions.Any(s => s.Id == id), Is.False, model.Status);
        await model.OpenCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession?.IsAssembled, Is.True, model.Status);
        Assert.That(model.SelectedSession!.ProjectPath, Is.EqualTo(path));
    }

    [Test]
    public async Task AssemblerProjectsPreserveSourceAddressAndEditsAcrossSaveAndReload()
    {
        var catalog = await client.GetAssemblersAsync();
        Assert.That(catalog.Architectures, Does.Contain("x86-real-16"));
        var source = Path.Combine(directory, $"factorial-{Guid.NewGuid():N}.asm");
        File.WriteAllText(source, "\t.i86\n\tmov cx,5\n\tcall factorial\n\tmov [0100],ax\n\tret\n\nfactorial proc\n\tcmp cx,1\n\tjle basis\n\tdec cx\n\tcall factorial\n\tjmp done\nbasis:\n\tmov ax,1\ndone:\n\tret\nfactorial endp\n");
        var session = await client.OpenAssemblerAsync(source, "x86-real-16");
        Assert.That(session.IsAssembled, Is.True);
        Assert.That(session.Programs.Single().Architecture, Is.EqualTo("x86-real-16"));
        var completed = await client.WaitForJobAsync((await client.DecompileAsync(session.Id)).Id);
        Assert.That(completed.State, Is.EqualTo(JobState.Completed), completed.Error);
        session = await client.GetSessionAsync(session.Id);
        var folder = Directory.CreateDirectory(Path.Combine(directory, "saved projects")).FullName;
        var path = Path.Combine(folder, "assembled.dcproject");
        await client.SaveProjectAsync(new(session.Id, path, session.Revision));
        var xml = File.ReadAllText(path);
        Assert.That(xml, Does.Contain("<asm").And.Contain(Path.GetFileName(source)).And.Not.Contain(directory));
        var reopened = await client.OpenBinaryAsync(path);
        Assert.That(reopened.IsAssembled, Is.True);
        Assert.That((await client.GetProjectDetailsAsync(reopened.Id)).Programs.Single().Path, Is.EqualTo(source));
        var second = await client.WaitForJobAsync((await client.DecompileAsync(reopened.Id)).Id);
        Assert.That(second.State, Is.EqualTo(JobState.Completed), second.Error);
        var bad = Assert.ThrowsAsync<HostException>(() => client.OpenAssemblerAsync(source, "x86-protected-64-nonexistent"));
        Assert.That(bad!.Code, Is.EqualTo("UnknownArchitecture"));
        var address = Assert.ThrowsAsync<HostException>(() => client.OpenAssemblerAsync(source, "x86-real-16", "not-an-address"));
        Assert.That(address!.Code, Is.EqualTo("InvalidAddress"));
        var based = await client.OpenAssemblerAsync(source, "x86-real-16", "0800:0100");
        Assert.That((await client.GetMemoryMapAsync(based.Id, based.Programs.Single().Id))[0].Address, Is.EqualTo("0800:0100"));
        based = await client.SetCommentAsync(new(based.Id, based.Programs.Single().Id, "0800:0100", "entry", based.Revision));
        var basedPath = Path.Combine(folder, "based.dcproject");
        await client.SaveProjectAsync(new(based.Id, basedPath, based.Revision));
        var restored = await client.OpenBinaryAsync(basedPath);
        var details = (await client.GetProjectDetailsAsync(restored.Id)).Programs.Single();
        Assert.That(details.AssemblerArchitecture, Is.EqualTo("x86-real-16"));
        Assert.That(details.AssemblerLoadAddress, Is.EqualTo("0800:0100"));
        Assert.That((await client.GetCommentAsync(new(restored.Id, details.Id, "0800:0100"))).Text, Is.EqualTo("entry"));
        await client.SaveProjectAsync(new(restored.Id, null, restored.Revision));
        File.WriteAllText(source, "\t.i86\n\tdec cx\n\tret\n");
        var changed = await client.OpenBinaryAsync(basedPath);
        var page = await client.GetDisassemblyAsync(new(changed.Id, changed.Programs.Single().Id, "0800:0100", 1));
        Assert.That(page.Items.Single().Text, Does.Contain("dec"));
    }

    [Test]
    public async Task ProceduresAreFilteredSortedEditedAndTracedAcrossRestart()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var store = Path.Combine(directory, $"procedures-{Guid.NewGuid():N}");
        SessionInfo session;
        ProcedureInfo target;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(path);
            Assert.That((await WaitAsync(first, first.StartScan(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            var all = first.GetProcedures(new(session.Id));
            Assert.That(all.Items.All(item => item.Segment == ".text"), Is.True);
            var roots = first.GetProcedures(new(session.Id, BaseFilter: ProcedureFilter.Roots));
            var leaves = first.GetProcedures(new(session.Id, BaseFilter: ProcedureFilter.Leaves));
            Assert.That(roots.Total, Is.GreaterThan(0).And.LessThan(all.Total));
            Assert.That(leaves.Total, Is.GreaterThan(0).And.LessThan(all.Total));
            Assert.That(roots.Items.All(item => item.IsRoot) && leaves.Items.All(item => item.IsLeaf), Is.True);
            var byName = first.GetProcedures(new(session.Id, SortBy: ProcedureSort.Name)).Items.Select(item => item.Name).ToArray();
            Assert.That(byName, Is.EqualTo(byName.Order(StringComparer.OrdinalIgnoreCase).ToArray()));
            var descending = first.GetProcedures(new(session.Id, SortBy: ProcedureSort.Name, Descending: true)).Items.Select(item => item.Name);
            Assert.That(descending, Is.EqualTo(byName.Reverse()));

            target = leaves.Items[0];
            var invalid = await first.CheckSignatureAsync(new(session.Id, target.ProgramId, "this is not C"));
            Assert.That(invalid.Valid, Is.False);
            var valid = await first.CheckSignatureAsync(new(session.Id, target.ProgramId, "int edited_leaf(int a)"));
            Assert.That(valid, Is.EqualTo(new SignatureCheck(true, "edited_leaf", null)));
            session = await first.EditProcedureAsync(new(session.Id, target.Id, "ignored_name", "int edited_leaf(int a)",
                true, false, true, false, null, session.Revision));
            session = await first.SetDebugTraceAsync(new(session.Id, target.Id, true, session.Revision));
            var edited = first.GetProcedures(new(session.Id, Filter: "edited_leaf")).Items.Single();
            Assert.That(edited.Id, Is.EqualTo(target.Id));
            Assert.That(edited.DecoratedName, Is.EqualTo("edited_leaf (D)"));
            var user = await first.GetProcedureUserAsync(new(session.Id, target.Id));
            Assert.That(user.Terminates && user.DebugTrace && user.Signature == "int edited_leaf(int a)", Is.True);
            Assert.That((await WaitAsync(first, first.Start(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            Assert.That(first.ListOutputs(session.Id).Any(output => first.GetOutput(new(session.Id, output.Id)).Text.Contains("edited_leaf")), Is.True);
            var completed = Assert.ThrowsAsync<RequestException>(() => first.MarkProcedureAsync(
                new(session.Id, target.ProgramId, target.Address, null, session.Revision)));
            Assert.That(completed!.Code, Is.EqualTo("AnalysisCompleted"));
        }
        await using var restored = new SessionManager(runtime!, store);
        var reloaded = await restored.GetProcedureUserAsync(new(session.Id, target.Id));
        Assert.That(reloaded.Name, Is.EqualTo("edited_leaf"));
        Assert.That(reloaded.Terminates && reloaded.DebugTrace, Is.True, "Procedure edits must be replayed after restart.");
        Assert.That((await restored.GetProcedureAsync(new(session.Id, target.Id))).Source.Text, Does.Contain("edited_leaf"));
    }

    [Test]
    public async Task AnalysisPhasesCodeViewsAndUserDeclarationsSurviveRestart()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var store = Path.Combine(directory, $"phases-{Guid.NewGuid():N}");
        SessionInfo session;
        ProcedureInfo target;
        string label;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(path);
            Assert.That((await WaitAsync(first, first.StartNextPhase(session.Id))).Stage, Is.EqualTo("Scanned"));
            session = first.GetSession(session.Id);
            Assert.That(session.AnalysisStage, Is.EqualTo(AnalysisStage.Scanned));
            target = first.GetProcedures(new(session.Id, BaseFilter: ProcedureFilter.Leaves)).Items[0];
            var programId = target.ProgramId;

            var ir = await first.GetProcedureCodeAsync(new(session.Id, target.Id));
            Assert.That(ir.Stage, Is.EqualTo(AnalysisStage.Scanned));
            Assert.That(ir.Code.Lines.SelectMany(line => line.Spans).Any(span => span.TargetKind == "block" && span.Style == "label"), Is.True);
            var listing = await first.GetListingAsync(new(session.Id, programId, target.Address, 20));
            Assert.That(listing.Lines[0].Kind, Is.EqualTo("label"));
            Assert.That(listing.Lines[0].Spans[0].ProcedureId, Is.EqualTo(target.Id));
            Assert.That(listing.Lines.Where(line => line.Kind == "code").SelectMany(line => line.Spans).Any(span => span.Style == "mnemonic"), Is.True);
            Assert.That(listing.NextAddress, Is.Not.Null);

            var graph = await first.GetFlowGraphAsync(new(session.Id, target.Id));
            Assert.That(graph.Nodes, Is.Not.Empty);
            Assert.That(graph.Nodes[0].Lines, Is.Not.Empty);
            Assert.That(graph.Edges.All(edge => graph.Nodes.Any(node => node.Id == edge.From) && graph.Nodes.Any(node => node.Id == edge.To)), Is.True);
            label = graph.Nodes[0].Id;
            if (graph.Nodes.Count > 1)
            {
                var conflict = Assert.ThrowsAsync<RequestException>(() => first.SetBlockLabelAsync(
                    new(session.Id, target.Id, label, graph.Nodes[1].Id, session.Revision)));
                Assert.That(conflict!.Code, Is.EqualTo("InvalidLabel"));
            }
            session = await first.SetBlockLabelAsync(new(session.Id, target.Id, label, "start_here", session.Revision));
            Assert.That((await first.GetFlowGraphAsync(new(session.Id, target.Id))).Nodes[0].Name, Is.EqualTo("start_here"));
            Assert.That((await first.GetProcedureCodeAsync(new(session.Id, target.Id))).Code.Lines
                .SelectMany(line => line.Spans).Any(span => span.Text == "start_here"), Is.True);

            session = await first.SetCommentAsync(new(session.Id, programId, target.Address, "Entry of the leaf", session.Revision));
            listing = await first.GetListingAsync(new(session.Id, programId, target.Address, 20));
            Assert.That(listing.Lines[0].Spans[0].Text, Is.EqualTo("; Entry of the leaf"));
            Assert.That(listing.Lines[1].Kind, Is.EqualTo("label"));

            var declaration = await first.GetDeclarationAsync(new(session.Id, programId, target.Address));
            Assert.That(declaration.IsProcedure && declaration.Text == target.Name, Is.True);
            Assert.That((await first.CheckDeclarationAsync(new(session.Id, programId, target.Address, "int g;"))).Valid, Is.False,
                "Global declarations are not accepted where a procedure starts.");
            Assert.That(await first.CheckDeclarationAsync(new(session.Id, programId, target.Address, "int renamed_leaf(int x)")),
                Is.EqualTo(new DeclarationCheck(true, "Signature", "renamed_leaf", null)));
            session = await first.SetDeclarationAsync(new(session.Id, programId, target.Address, "int renamed_leaf(int x)", session.Revision));
            var renamed = first.GetProcedures(new(session.Id, Filter: "renamed_leaf")).Items.Single();
            Assert.That(renamed.Id, Is.EqualTo(target.Id));
            Assert.That(renamed.Signature, Is.EqualTo("int renamed_leaf(int x)"));

            var data = (await first.GetMemoryMapAsync(new(session.Id, programId))).First(region => region.Name == ".data");
            Assert.That((await first.CheckDeclarationAsync(new(session.Id, programId, data.Address, "int g_counter;"))).Kind, Is.EqualTo("Global"));
            session = await first.SetDeclarationAsync(new(session.Id, programId, data.Address, "int g_counter;", session.Revision));
            var globals = await first.GetGlobalsCodeAsync(new(session.Id, programId, data.Address));
            Assert.That(globals.Lines.Any(line => line.Address == data.Address && string.Concat(line.Spans.Select(span => span.Text)).Contains("g_counter")), Is.True);
            var unscanned = await first.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Unscanned));
            Assert.That(unscanned.View, Is.EqualTo(SearchView.Code), "Forms renders unscanned fragments as code.");
            Assert.That(unscanned.Items.All(hit => hit.Kind == "unknown" && hit.Length > 0), Is.True);

            Assert.That((await WaitAsync(first, first.StartNextPhase(session.Id))).Stage, Is.EqualTo("Analyzed"));
            session = first.GetSession(session.Id);
            Assert.That((await first.GetProcedureCodeAsync(new(session.Id, target.Id))).Stage, Is.EqualTo(AnalysisStage.Analyzed));
            var refused = Assert.ThrowsAsync<RequestException>(() => first.MarkProcedureAsync(new(session.Id, programId, data.Address, null, session.Revision)));
            Assert.That(refused!.Code, Is.EqualTo("AnalysisCompleted"));
            Assert.That((await WaitAsync(first, first.StartNextPhase(session.Id))).Stage, Is.EqualTo("Completed"));
            session = first.GetSession(session.Id);
            Assert.That(Assert.Throws<RequestException>(() => first.StartNextPhase(session.Id))!.Code, Is.EqualTo("AlreadyStarted"));
            Assert.That(first.ListOutputs(session.Id).Any(output => first.GetOutput(new(session.Id, output.Id)).Text.Contains("renamed_leaf")), Is.True);
            var structured = await first.GetProcedureCodeAsync(new(session.Id, target.Id));
            Assert.That(structured.Code.Lines.SelectMany(line => line.Spans).Any(span => span.Style == "keyword"), Is.True);

            var stale = Assert.ThrowsAsync<RequestException>(() => first.RestartAsync(new(session.Id, session.Revision - 1)));
            Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
            session = await first.RestartAsync(new(session.Id, session.Revision));
            Assert.That(session.AnalysisStage == AnalysisStage.Initial && session.JobId is null, Is.True);
            Assert.That(Assert.Throws<RequestException>(() => first.GetProcedures(new(session.Id)))!.Code, Is.EqualTo("NotReady"));
            Assert.That(first.GetState().Sessions.Single(item => item.Session.Id == session.Id).ProcedureCount, Is.Zero);
            Assert.That((await first.GetCommentAsync(new(session.Id, programId, target.Address))).Text, Is.EqualTo("Entry of the leaf"));
            Assert.That((await WaitAsync(first, first.StartNextPhase(session.Id))).Stage, Is.EqualTo("Scanned"));
            session = first.GetSession(session.Id);
            Assert.That((await first.GetFlowGraphAsync(new(session.Id, target.Id))).Nodes.Single(node => node.Id == label).Name, Is.EqualTo("start_here"),
                "Block labels are replayed before scanning after a restart.");
            Assert.That((await WaitAsync(first, first.Start(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            Assert.That(first.GetProcedures(new(session.Id, Filter: "renamed_leaf")).Items.Single().Id, Is.EqualTo(target.Id),
                "Restarting must keep procedure identity and user declarations.");
            Assert.That(first.ListOutputs(session.Id).Any(output => first.GetOutput(new(session.Id, output.Id)).Text.Contains("Entry of the leaf")), Is.True,
                "Comments are injected by the scanner after a restart.");
        }
        await using var restored = new SessionManager(runtime!, store);
        Assert.That(restored.GetProcedures(new(session.Id, Filter: "renamed_leaf")).Items.Single().Id, Is.EqualTo(target.Id));
        Assert.That((await restored.GetProcedureAsync(new(session.Id, target.Id))).Source.Text, Does.Contain("renamed_leaf"));
    }

    [Test]
    public async Task CodeViewIsAWholeProgramVirtualDocumentSynchronizedLikeForms()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        await using var host = new SessionManager(runtime!, Path.Combine(directory, $"codeview-{Guid.NewGuid():N}"));
        var session = await host.OpenAsync(path);
        Assert.That((await WaitAsync(host, host.StartScan(session.Id))).State, Is.EqualTo(JobState.Completed));
        session = host.GetSession(session.Id);
        var programId = session.Programs.Single().Id;
        var procedures = host.GetProcedures(new(session.Id)).Items;
        var info = await host.GetCodeViewAsync(new(session.Id, programId));
        Assert.That(info.ListingLines, Is.GreaterThan(1000));
        Assert.That(info.CodeLines, Is.GreaterThan(procedures.Count));

        async Task<List<CodeLine>> ReadAll(CodePane pane, int total, string? segment = null)
        {
            var lines = new List<CodeLine>();
            for (int? offset = 0; offset is { } next;)
            {
                var page = await host.GetCodeViewLinesAsync(new(session.Id, programId, pane, next, 1000, segment));
                Assert.That(page.Total, Is.EqualTo(total));
                lines.AddRange(page.Lines);
                offset = page.NextOffset;
            }
            return lines;
        }
        var listing = await ReadAll(CodePane.Listing, info.ListingLines);
        var code = await ReadAll(CodePane.Code, info.CodeLines);
        Assert.That(listing, Has.Count.EqualTo(info.ListingLines));
        Assert.That(code, Has.Count.EqualTo(info.CodeLines));
        Assert.That(listing.Select(line => line.Kind).Distinct(), Is.SupersetOf(new[] { "label", "code", "data", "unknown" }));
        Assert.That(listing.Where(line => line.Kind == "label").Select(line => line.Spans[0].ProcedureId).Distinct().Count(),
            Is.EqualTo(listing.Count(line => line.Kind == "label")), "Each procedure entry is labelled once.");
        var target = procedures.First(procedure => listing.Any(line => line.Kind == "label" && line.Spans[0].ProcedureId == procedure.Id));
        Assert.That(code.Count(line => line.ProcedureId == target.Id), Is.GreaterThan(2));

        var position = await host.LocateInCodeViewAsync(new(session.Id, programId, target.Address));
        Assert.That(listing[position.ListingLine].Kind, Is.EqualTo("label"));
        Assert.That(position.ProcedureId, Is.EqualTo(target.Id));
        Assert.That(position.ProcedureName, Is.EqualTo(target.Name));
        Assert.That(code.FindIndex(line => line.ProcedureId == target.Id), Is.EqualTo(position.CodeLine),
            "The top of a procedure in the listing shows the top of its code.");
        var back = await host.SyncCodeViewAsync(new(session.Id, programId, CodePane.Code, position.CodeLine));
        Assert.That(back.ListingLine, Is.EqualTo(position.ListingLine));
        var lastOfTarget = code.FindLastIndex(line => line.ProcedureId == target.Id);
        var inside = await host.SyncCodeViewAsync(new(session.Id, programId, CodePane.Listing, position.ListingLine + 2));
        Assert.That(inside.CodeLine, Is.InRange(position.CodeLine, lastOfTarget));
        Assert.That(inside.ProcedureId, Is.EqualTo(target.Id));
        var unknown = listing.FindIndex(line => line.Kind == "unknown");
        var between = await host.SyncCodeViewAsync(new(session.Id, programId, CodePane.Listing, unknown));
        Assert.That(between.CodeLine, Is.InRange(0, info.CodeLines - 1), "Lines without code map to the end of the preceding code.");

        session = await host.SetCommentAsync(new(session.Id, programId, target.Address, "first\nsecond", session.Revision));
        var updated = await host.GetCodeViewAsync(new(session.Id, programId));
        Assert.That(updated.ListingLines, Is.EqualTo(info.ListingLines + 2));
        position = await host.LocateInCodeViewAsync(new(session.Id, programId, target.Address));
        var top = await host.GetCodeViewLinesAsync(new(session.Id, programId, CodePane.Listing, position.ListingLine, 3));
        Assert.That(top.Lines.Select(line => line.Kind), Is.EqualTo(new[] { "comment", "comment", "label" }));
        Assert.That(top.Lines[1].Spans[0].Text, Is.EqualTo("; second"));
        var stale = Assert.ThrowsAsync<RequestException>(() => host.GetCodeViewLinesAsync(new(session.Id, programId, CodePane.Listing,
            ExpectedRevision: info.Revision)));
        Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));

        var data = (await host.GetMemoryMapAsync(new(session.Id, programId))).First(region => region.Name == ".data");
        session = await host.SetDeclarationAsync(new(session.Id, programId, data.Address, "int g_view;", session.Revision));
        var globals = await host.GetCodeViewAsync(new(session.Id, programId, data.Address));
        var globalLines = await ReadAll(CodePane.Code, globals.CodeLines, data.Address);
        Assert.That(globalLines.All(line => line.ProcedureId is null), Is.True, "Globals views show only the segment's globals.");
        Assert.That(globalLines.Any(line => CodeViewControl.TextOf(line).Contains("g_view")), Is.True);
        var located = await host.LocateInCodeViewAsync(new(session.Id, programId, data.Address, data.Address));
        Assert.That(globalLines[located.CodeLine].Address, Is.EqualTo(data.Address));

        var large = Path.Combine(directory, $"codeview-large-{Guid.NewGuid():N}.raw");
        await File.WriteAllBytesAsync(large, new byte[4 * 1024 * 1024]);
        var raw = await host.OpenAsync(new OpenBinaryRequest(large, new("x86-protected-32", "elf-neutral", "00400000", "00400000")));
        var rawProgram = raw.Programs.Single().Id;
        var watch = Stopwatch.StartNew();
        var rawInfo = await host.GetCodeViewAsync(new(raw.Id, rawProgram));
        Assert.That(rawInfo.ListingLines, Is.EqualTo(4 * 1024 * 1024 / 16));
        var last = await host.GetCodeViewLinesAsync(new(raw.Id, rawProgram, CodePane.Listing, rawInfo.ListingLines - 1, 1));
        Assert.That(last.Lines.Single().Address, Is.EqualTo("007FFFF0"));
        Assert.That((await host.LocateInCodeViewAsync(new(raw.Id, rawProgram, "00600008"))).ListingLine, Is.EqualTo(0x200000 / 16));
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "Large images are paged, not rendered whole.");
    }

    [Test]
    public async Task SearchResultsAndImportsMatchFormsAndActOnSelections()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        await using var host = new SessionManager(runtime!, Path.Combine(directory, $"search-{Guid.NewGuid():N}"));
        var session = await host.OpenAsync(path);
        var programId = session.Programs.Single().Id;

        var strings = await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings, Strings: new()));
        Assert.That(strings.Total, Is.GreaterThan(0));
        Assert.That(strings.View, Is.EqualTo(SearchView.Strings));
        Assert.That(strings.Items.All(hit => hit.Length >= 5 && hit.Preview.Length == hit.Length && hit.Program == "main.exe"), Is.True);
        Assert.That(strings.Items.All(hit => hit.Kind is "code" or "data" or "unknown" && hit.Type is not null), Is.True);
        var asData = await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings, Strings: new(), View: SearchView.Data));
        Assert.That(asData.View, Is.EqualTo(SearchView.Data));
        Assert.That(asData.Items[0].Preview, Is.EqualTo(string.Join("", Encoding.ASCII.GetBytes(strings.Items[0].Preview).Take(16).Select(b => $"{b:X2} "))));
        var segments = await host.GetMemoryMapAsync(new(session.Id, programId));
        var check = await host.CheckSearchAreaAsync(new(session.Id, programId, ".text, .rdata"));
        Assert.That(check, Is.EqualTo(new SearchAreaCheck(true, ".text, .rdata", null)), "Segment lists separated by commas are parsed.");
        Assert.That((await host.CheckSearchAreaAsync(new(session.Id, programId, "[00401000-"))).Valid, Is.False);
        var rdata = segments.Single(segment => segment.Name == ".rdata");
        var limited = await host.SearchMemoryAsync(new(session.Id, programId, "", Count: 200, Mode: SearchMode.Strings, Strings: new(Areas: ".rdata")));
        Assert.That(limited.Total, Is.InRange(1, strings.Total));
        Assert.That(limited.Items.All(hit => string.CompareOrdinal(hit.Address, rdata.Address) >= 0), Is.True);
        var badArea = Assert.ThrowsAsync<RequestException>(() => host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings,
            Strings: new(Areas: "[1-"))));
        Assert.That(badArea!.Code, Is.EqualTo("InvalidSearchArea"));
        var wide = await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings,
            Strings: new(StringCharacters.Utf16LittleEndian, MinimumLength: 3)));
        Assert.That(wide.Items.All(hit => hit.Length % 2 == 0), Is.True);

        var selected = strings.Items.Take(2).Select(hit => hit.Address).ToArray();
        session = await host.MarkStringsAsync(new(session.Id, programId, selected, new(), session.Revision));
        var marked = await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings, Strings: new()));
        Assert.That(marked.Items.Take(2).All(hit => hit.Kind == "data" && hit.Type != strings.Items[0].Type), Is.True,
            "Mark strings types the selected hits, as Forms does.");
        var data = segments.Single(segment => segment.Name == ".data");
        var dataAddresses = new[] { data.Address, (await host.ReadMemoryAsync(new(session.Id, programId, data.Address, 16, Offset: 8))).Address };
        session = await host.MarkTypesAsync(new(session.Id, programId, dataAddresses, "i32", session.Revision));
        var typed = await host.ReadMemoryAsync(new(session.Id, programId, data.Address, 16));
        Assert.That(typed.Rows![0].Kinds![0] == 'd' && typed.Rows[0].Kinds![8] == 'd', Is.True);
        var revision = session.Revision;

        Assert.That((await WaitAsync(host, host.StartScan(session.Id))).State, Is.EqualTo(JobState.Completed));
        session = host.GetSession(session.Id);
        Assert.That(host.GetProcedures(new(session.Id)).Items.Any(), Is.True);
        Assert.That((await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Strings, Strings: new()))).Items
            .Take(2).All(hit => hit.Kind == "data"), Is.True, "Marked strings are replayed after scanning.");
        var procedures = await host.SearchMemoryAsync(new(session.Id, programId, "", Count: 200, Mode: SearchMode.Procedures));
        Assert.That(procedures.Total, Is.EqualTo(host.GetProcedures(new(session.Id)).Total));
        Assert.That(procedures.Items.All(hit => hit.ProcedureId is not null && hit.Type == "procedure"), Is.True);
        var unchanged = await host.MarkProceduresAsync(new(session.Id, programId, procedures.Items.Take(2).Select(hit => hit.Address).ToArray(),
            null, session.Revision));
        Assert.That(unchanged.Revision, Is.EqualTo(session.Revision), "Existing procedures are not marked again.");
        var unscanned = await host.SearchMemoryAsync(new(session.Id, programId, "", Mode: SearchMode.Unscanned));
        Assert.That(unscanned.View, Is.EqualTo(SearchView.Code));

        var callees = procedures.Items.Take(5).Select(hit => hit.Address).ToArray();
        var single = await host.FindReferencesAsync(new(session.Id, programId, callees[1]));
        var several = await host.FindReferencesAsync(new(session.Id, programId, callees[0], Addresses: callees));
        Assert.That(several.Total, Is.GreaterThanOrEqualTo(single.Total));
        Assert.That(several.View, Is.EqualTo(SearchView.Code));

        var byModule = await host.GetImportsAsync(new(session.Id, programId, SortBy: ImportSort.Module));
        var byModuleDescending = await host.GetImportsAsync(new(session.Id, programId, SortBy: ImportSort.Module, Descending: true));
        Assert.That(byModule.Items.Select(item => item.Module), Is.EqualTo(byModule.Items.Select(item => item.Module).Order(StringComparer.CurrentCulture)));
        Assert.That(byModuleDescending.Items.Select(item => item.Module), Is.EqualTo(byModule.Items.Select(item => item.Module).Reverse()));
        var byAddress = await host.GetImportsAsync(new(session.Id, programId));
        Assert.That(byAddress.Items.Select(item => item.Address), Is.Ordered.Using((IComparer<string>) StringComparer.Ordinal));
        Assert.That(byAddress.Items.Where(item => item.Module == "driver.dll").Select(item => item.Name),
            Has.All.Match("^[0-9]+( \\(.+\\))?$"), "Ordinal imports show the ordinal and any resolved name, as in Forms.");
        Assert.That(revision, Is.GreaterThan(0));
    }

    [Test]
    public async Task ResourcesAreDecodedForPreviewByTheEngine()
    {
        static Reko.Core.Loading.ResourcePreview Decode(string type, byte[] bytes, string name = "1-en") =>
            Reko.Core.Loading.ResourceDecoder.Decode(new Reko.Core.ProgramResourceInstance { Type = type, Name = name, Bytes = bytes });
        byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);

        var table = new List<byte>();
        for (var i = 0; i < 16; ++i)
        {
            var text = i == 2 ? "Hello" : "";
            table.AddRange(BitConverter.GetBytes((ushort) text.Length));
            table.AddRange(Utf16(text));
        }
        var strings = Decode("STRING", table.ToArray(), "7-en-US");
        Assert.That(strings.Kind, Is.EqualTo(Reko.Core.Loading.ResourcePreviewKind.Table));
        Assert.That(strings.Entries!.Single(), Is.EqualTo(new Reko.Core.Loading.ResourcePreviewEntry("98", "Hello")), "Block 7 holds IDs 96 to 111.");

        var dib = new byte[40 + 16 * 32 * 4];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(16).CopyTo(dib, 4);
        BitConverter.GetBytes(32).CopyTo(dib, 8);
        BitConverter.GetBytes((ushort) 1).CopyTo(dib, 12);
        BitConverter.GetBytes((ushort) 32).CopyTo(dib, 14);
        var icon = Decode("ICON", dib);
        Assert.That(icon.Kind, Is.EqualTo(Reko.Core.Loading.ResourcePreviewKind.Image));
        Assert.That(icon.ImageFormat, Is.EqualTo(".ico"));
        Assert.That(icon.Image![..6], Is.EqualTo(new byte[] { 0, 0, 1, 0, 1, 0 }));
        Assert.That(icon.Description, Is.EqualTo("Icon 16x16, 32 bpp"));

        var menu = new List<byte> { 0, 0, 0, 0 };
        menu.AddRange(BitConverter.GetBytes((ushort) (0x10 | 0x80)));
        menu.AddRange(Utf16("&File\0"));
        menu.AddRange(BitConverter.GetBytes((ushort) 0x80));
        menu.AddRange(BitConverter.GetBytes((ushort) 100));
        menu.AddRange(Utf16("E&xit\0"));
        Assert.That(Decode("MENU", menu.ToArray()).Text, Is.EqualTo("MENU\n  POPUP \"&File\"\n    MENUITEM \"E&xit\", 100\n"));

        var manifest = Decode("MANIFEST", Encoding.UTF8.GetBytes("<assembly/>"));
        Assert.That(manifest.Kind == Reko.Core.Loading.ResourcePreviewKind.Text && manifest.Text == "<assembly/>", Is.True);
        Assert.That(Decode("RCDATA", [1, 2, 3]).Kind, Is.EqualTo(Reko.Core.Loading.ResourcePreviewKind.Binary));
        Assert.That(Decode("DIALOG", [1, 2]).Kind, Is.EqualTo(Reko.Core.Loading.ResourcePreviewKind.Binary), "Truncated resources are reported, not thrown.");

        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var session = await client.OpenBinaryAsync(Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe"));
        var program = session.Programs.Single();
        var resources = await client.GetResourcesAsync(new(session.Id, program.Id));
        Assert.That(resources.Items, Is.Not.Empty);
        foreach (var resource in resources.Items)
        {
            var preview = await client.PreviewResourceAsync(new(session.Id, program.Id, resource.Id, ExpectedRevision: session.Revision));
            Assert.That(preview.Kind, Is.Not.EqualTo("Binary").Or.Property("Description").Not.Contains("could not"), $"{resource.Path}: {preview.Description}");
            if (resource.Type == "MANIFEST")
                Assert.That(preview.Text, Does.Contain("assembly"));
        }
    }

    [Test]
    public async Task MemoryViewCommandsRunInTheHostAndReplayAfterRestart()
    {
        var store = Path.Combine(directory, $"memory-{Guid.NewGuid():N}");
        SessionInfo session;
        Guid programId;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(binary);
            programId = session.Programs.Single().Id;
            session = await first.SetInstructionRegisterValuesAsync(new(session.Id, programId, "0000000000400078",
                [new("rcx", "10")], session.Revision));
            session = await first.SetTextEncodingAsync(new(session.Id, programId, "iso-8859-1", session.Revision));
            var unknown = Assert.ThrowsAsync<RequestException>(() =>
                first.MarkTypeAsync(new(session.Id, programId, "0000000000400010", null, "a4u16", session.Revision)));
            Assert.That(unknown!.Code, Is.EqualTo("InvalidType"));
            var marked = await first.MarkTypeAsync(new(session.Id, programId, "0000000000400010", "0000000000400017", "au16", session.Revision));
            Assert.That(marked.Size, Is.EqualTo(8));
            session = first.GetSession(session.Id);
            Assert.That((await WaitAsync(first, first.StartScan(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            session = await first.MarkProcedureAsync(new(session.Id, programId, "000000000040007D", null, session.Revision));
            Assert.That(first.GetProcedures(new(session.Id)).Items.Select(item => item.Address), Does.Contain("000000000040007D"));
            var memory = await first.ReadMemoryAsync(new(session.Id, programId, "0000000000400000", 128));
            var row = memory.Rows![1];
            Assert.That(row.Kinds![0], Is.EqualTo('d'), "Marked types must be classified as data.");
            Assert.That(memory.Rows![7].Kinds![8], Is.EqualTo('c'), "Scanned code must be classified as code.");
            Assert.That(row.Addresses![3], Is.EqualTo("0000000000400013"));
            Assert.That(memory.Labels!.Select(label => label.Address), Does.Contain("0000000000400078"));
            Assert.That(memory.PreviousAddress, Is.Null);
            var offset = await first.ReadMemoryAsync(new(session.Id, programId, "0000000000400000", 16, Offset: 0x78));
            Assert.That(offset.Address, Is.EqualTo("0000000000400078"));
            Assert.That((await first.ReadMemoryAsync(new(session.Id, programId, "0000000000400078", 16))).PreviousAddress, Is.EqualTo("0000000000400068"));
            Assert.That((await first.ReadMemoryAsync(new(session.Id, programId, "0000000000400008", 16))).PreviousAddress, Is.EqualTo("0000000000400000"));
            Assert.That((await first.DumpMemoryAsync(new(session.Id, programId, "0000000000400078", "000000000040007D"))).Text, Does.Contain("B8"));
            Assert.That(await first.ReadPointerAsync(new(session.Id, programId, "0000000000400018")), Is.EqualTo("0000000000400078"));
            var map = await first.GetImageMapAsync(new(session.Id, programId, 1, Mark: "0000000000400078"));
            Assert.That(map.Segments.Single().Cells[0x78], Is.EqualTo('c'));
            Assert.That(map.Segments.Single().Cells[0x10], Is.EqualTo('d'));
            Assert.That(map.MarkCell, Is.EqualTo(0x78));
            var tooFine = Assert.ThrowsAsync<RequestException>(() => first.GetImageMapAsync(new(session.Id, programId, 1, MaxCells: 10)));
            Assert.That(tooFine!.Code, Is.EqualTo("ZoomTooFine"));
            Assert.That(SessionManager.GetVisualizers().Select(item => item.Id), Is.EqualTo(new[] { "ascii", "codedata", "heatmap" }));
            var picture = await first.VisualizeAsync(new(session.Id, programId, "codedata", "0000000000400000", 4096));
            Assert.That(picture.Colors, Has.Length.EqualTo(126));
            Assert.That(picture.Annotations.Select(item => item.Offset), Does.Contain(0x78L));
            var pattern = await first.SearchMemoryAsync(new(session.Id, programId, "B8 2A ?? 00", Mode: SearchMode.Pattern));
            Assert.That(pattern.Items.Select(hit => hit.Address), Does.Contain("0000000000400078"));
            var instruction = (await first.GetDisassemblyAsync(new(session.Id, programId, "0000000000400078", 1))).Items.Single();
            Assert.That(instruction.Label, Is.Not.Null);
            Assert.That(instruction.Parts![0].Kind, Is.EqualTo("mnemonic"));
            var notCall = Assert.ThrowsAsync<RequestException>(() => first.SetCallSiteAsync(new(session.Id, programId, "0000000000400078", true, session.Revision)));
            Assert.That(notCall!.Code, Is.EqualTo("NotACall"));
        }
        await using var restored = new SessionManager(runtime!, store);
        var values = await restored.GetInstructionRegisterValuesAsync(new(session.Id, programId, "0000000000400078"));
        Assert.That(values.Values, Is.EqualTo(new RegisterValue[] { new("rcx", "10") }));
        Assert.That((await restored.GetProgramPropertiesAsync(new(session.Id, programId))).TextEncoding, Is.EqualTo("iso-8859-1"));
        var replayed = await restored.ReadMemoryAsync(new(session.Id, programId, "0000000000400010", 16));
        Assert.That(replayed.Rows![0].Kinds![0], Is.EqualTo('d'));
        Assert.That(restored.GetProcedures(new(session.Id)).Items.Select(item => item.Address), Does.Contain("000000000040007D"));
        Assert.That((await restored.GetDisassemblyAsync(new(session.Id, programId, "000000000040007D", 1))).Items.Single().Label, Is.Not.Null,
            "The marked procedure must be rescanned after restart.");
    }

    [AvaloniaTest]
    public async Task CodeViewAndFormsAnalysisActionsWorkInTheGui()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var dialogs = new ScriptedDialogs();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path), dialogs: dialogs);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            Assert.That(model.NextPhaseText, Is.EqualTo("_Scan program"));
            Assert.That(model.RestartCommand.CanExecute(null), Is.False);
            await model.NextPhaseCommand.ExecuteAsync(null);
            var session = model.SelectedSession!;
            Assert.That(session.AnalysisStage, Is.EqualTo(AnalysisStage.Scanned), model.Status);
            Assert.That(model.NextPhaseText, Is.EqualTo("Analyze _data flow"));
            Assert.That(model.PhaseText, Is.EqualTo("Phase: Scanned"));

            ProcedureInfo? caller = null;
            CodeSpan? link = null;
            foreach (var procedure in model.FilteredProcedures)
            {
                var lines = (await client.GetProcedureCodeAsync(new(session.Id, procedure.Id))).Code.Lines;
                link = lines.SelectMany(line => line.Spans).FirstOrDefault(span => span.TargetKind == "procedure" && span.ProcedureId is { } id && id != procedure.Id);
                if (link is not null) { caller = procedure; break; }
            }
            Assert.That(caller, Is.Not.Null, "The sample must contain a procedure calling another procedure.");
            model.SelectedProcedure = caller;
            await model.OpenProcedureCommand.ExecuteAsync(null);
            var code = model.OpenDocuments.OfType<CodeDocument>().Single();
            var programId = code.Program.Id;
            var info = await client.GetCodeViewAsync(new(session.Id, programId));
            Assert.That(code.Listing, Has.Count.EqualTo(info.ListingLines), "The listing is the whole image, as in Forms.");
            Assert.That(code.Code, Has.Count.EqualTo(info.CodeLines), "The code pane holds every procedure, as in Forms.");
            Assert.That(code.CodeHeader, Does.Contain("Intermediate code"));
            Assert.That(code.SelectedListingLine!.Kind, Is.EqualTo("label"));
            Assert.That(code.SelectedListingLine.Spans[0].ProcedureId, Is.EqualTo(caller!.Id));
            Assert.That(code.ProcedureId, Is.EqualTo(caller.Id));
            Assert.That(code.Code[code.CodeTop].ProcedureId, Is.EqualTo(caller.Id));
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<CodeViewControl>().Count(view => view.Lines?.Count > 0), Is.GreaterThanOrEqualTo(2),
                "The listing and the code must both render.");
            await Task.Delay(100);
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(code.ListingTop, Is.EqualTo(code.SelectedListing), "Rendering must keep the procedure at the top of the listing.");
            Assert.That(code.Code[code.CodeTop].ProcedureId, Is.EqualTo(caller.Id));

            async Task Until(Func<bool> condition, string message)
            {
                for (var i = 0; i < 200 && !condition(); ++i) await Task.Delay(20);
                Assert.That(condition(), Is.True, message);
            }
            var allCode = new List<CodeLine>();
            for (int? offset = 0; offset is { } next;)
            {
                var page = await client.GetCodeViewLinesAsync(new(session.Id, programId, CodePane.Code, next, 1000));
                allCode.AddRange(page.Lines);
                offset = page.NextOffset;
            }
            var otherLine = allCode.FindIndex(line => line.ProcedureId is { } id && id != caller.Id);
            var listingTop = code.ListingTop;
            code.CodeTop = otherLine;
            await Until(() => code.ListingTop != listingTop, "Scrolling the code pane scrolls the listing.");
            Assert.That(code.ProcedureId, Is.EqualTo(allCode[otherLine].ProcedureId));
            var codeTop = code.CodeTop;
            code.ListingTop = listingTop;
            await Until(() => code.CodeTop != codeTop, "Scrolling the listing scrolls the code pane.");
            Assert.That(code.ProcedureId, Is.EqualTo(caller.Id));
            var listingView = window.GetVisualDescendants().OfType<CodeViewControl>().First(view => ReferenceEquals(view.Lines, code.Listing));
            var scroller = listingView.FindAncestorOfType<ScrollViewer>()!;
            codeTop = code.CodeTop;
            scroller.Offset = new global::Avalonia.Vector(0, (code.ListingTop - 30) * 18.0);
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Until(() => code.ListingTop == listingTop - 30 && code.CodeTop != codeTop, "Scrolling the listing control synchronizes the code pane.");
            code.ListingTop = listingTop;
            await Until(() => code.CodeTop == codeTop, "Scrolling back restores the code position.");

            await code.NavigateCommand!.ExecuteAsync(link);
            Assert.That(code.ProcedureId, Is.EqualTo(link!.ProcedureId), "Following a call shows the callee, as in Forms.");
            await code.BackCommand!.ExecuteAsync(null);
            Assert.That(code.ProcedureId, Is.EqualTo(caller.Id));

            code.SelectedListing = code.ListingTop;
            dialogs.Prompts.Enqueue("int gui_caller(void)");
            await code.EditDeclarationCommand!.ExecuteAsync(null);
            Assert.That(dialogs.DeclarationChecks.Single(), Is.EqualTo(new DeclarationCheck(true, "Signature", "gui_caller", null)));
            Assert.That(code.ProcedureName, Is.EqualTo("gui_caller"), model.Status);
            Assert.That(code.Title, Is.EqualTo("gui_caller"));

            code.SelectedListing = Enumerable.Range(code.ListingTop, 50).First(index => code.Listing[index].Kind == "code");
            var commented = code.SelectedListingLine!.Address;
            dialogs.Prompts.Enqueue("GUI comment");
            await code.EditCommentCommand!.ExecuteAsync(null);
            var listing = await client.GetListingAsync(new(session.Id, code.Program.Id, commented!, 5));
            Assert.That(listing.Lines[0].Spans[0].Text, Is.EqualTo("; GUI comment"), model.Status);

            await code.ViewGraphCommand!.ExecuteAsync(null);
            Assert.That(code.ShowGraph && code.Graph!.Nodes.Count > 0, Is.True);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var graph = window.GetVisualDescendants().OfType<FlowGraphControl>().Single();
            Assert.That(graph.NodeBounds, Has.Count.EqualTo(code.Graph!.Nodes.Count));
            code.SelectedNode = code.Graph.Nodes[0];
            dialogs.Prompts.Enqueue("gui_block");
            await code.EditLabelCommand!.ExecuteAsync(null);
            Assert.That(code.Graph!.Nodes[0].Name, Is.EqualTo("gui_block"), model.Status);
            await code.ViewCodeCommand!.ExecuteAsync(null);
            Assert.That(code.ShowGraph, Is.False);
            var callerCode = (await client.GetCodeViewLinesAsync(new(session.Id, programId, CodePane.Code, code.CodeTop, 200))).Lines;
            Assert.That(callerCode.SelectMany(line => line.Spans).Any(span => span.Text == "gui_block"), Is.True);

            await model.NextPhaseCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Analyzed), model.Status);
            Assert.That(code.Stage, Is.EqualTo(AnalysisStage.Analyzed));
            Assert.That(model.NextPhaseText, Is.EqualTo("Reconstruct data _types"));

            await model.RestartCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Initial), model.Status);
            Assert.That(model.OpenDocuments.OfType<CodeDocument>(), Is.Empty, "Restarting closes the documents, as in Forms.");
            await model.DecompileCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Completed), model.Status);
            Assert.That(model.Procedures.Select(procedure => procedure.Name), Does.Contain("gui_caller"));
            var output = model.OpenDocuments.First(document => document.Colorize);
            Assert.That(output.Lines.SelectMany(line => line.Spans).Any(span => span.Style == "keyword"), Is.True);
            var outputs = await client.ListOutputsAsync(model.SelectedSession!.Id);
            Assert.That(outputs.Any(item => client.GetOutputAsync(model.SelectedSession!.Id, item.Id).Result.Text.Contains("GUI comment")), Is.True,
                "Comments reach the decompiled code once the analysis is restarted.");
            model.SelectedProcedure = model.Procedures.First(procedure => procedure.Name == "gui_caller");
            await model.OpenProcedureCommand.ExecuteAsync(null);
            Assert.That(model.OpenDocuments.OfType<CodeDocument>().Single().CodeHeader, Does.Contain("Decompiled code"));
            await model.ShowUnscannedCommand.ExecuteAsync(null);
            Assert.That(model.Status, Does.StartWith("Unscanned fragments:"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task SearchResultsResourcesAndImportsWorkInTheGui()
    {
        var root = Path.GetFullPath("../../../../../../", TestContext.CurrentContext.TestDirectory);
        var path = Path.Combine(root, "subjects/PE/x86/import-ordinals/main.exe");
        var dialogs = new ScriptedDialogs();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(path), dialogs: dialogs);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            dialogs.StringSearches.Enqueue(new(Areas: ".rdata"));
            await model.FindStringsCommand.ExecuteAsync(null);
            Assert.That(model.SearchTitle, Is.EqualTo("Strings"));
            Assert.That(model.SearchHits, Is.Not.Empty, model.Status);
            Assert.That(model.IsStringsView && model.MarkSearchStringsCommand.CanExecute(null) == false, Is.True,
                "Marking needs a selection.");
            model.SelectedSearchItems.Add(model.SearchHits[0]);
            model.SelectedSearchItems.Add(model.SearchHits[1]);
            Assert.That(model.MarkSearchStringsCommand.CanExecute(null) && !model.MarkSearchTypeCommand.CanExecute(null), Is.True);
            await model.ViewSearchAsCommand.ExecuteAsync("Data");
            Assert.That(model.IsDataView, Is.True);
            Assert.That(model.SearchHits[0].Preview, Does.Match("^([0-9A-F]{2} )+$"));
            await model.ViewSearchAsCommand.ExecuteAsync("Strings");
            model.SelectedSearchItems.Add(model.SearchHits[0]);
            model.SelectedSearchItems.Add(model.SearchHits[1]);
            await model.MarkSearchStringsCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits.Take(2).All(hit => hit.Kind == "data"), Is.True, model.Status);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var results = window.GetVisualDescendants().OfType<ListBox>().Single(list => ReferenceEquals(list.ItemsSource, model.SearchHits));
            Assert.That(results.SelectionMode.HasFlag(SelectionMode.Multiple), Is.True);
            results.SelectedItems!.Clear();
            results.SelectedItems.Add(model.SearchHits[2]);
            results.SelectedItems.Add(model.SearchHits[3]);
            Assert.That(model.SelectedSearchItems, Is.EquivalentTo(new object[] { model.SearchHits[2], model.SearchHits[3] }),
                "Selecting rows in the list selects them for the result commands.");
            Assert.That(results.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header),
                Is.SupersetOf(new[] { "View as _code", "View as _strings", "View as _data", "Mark _procedure entry", "Mark _type...",
                    "Mark selection as _strings", "Find _what points here" }));

            model.SelectedSearchHit = model.SearchHits[0];
            await model.OpenSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.OpenDocuments.OfType<MemoryDocument>().Single().Address, Is.EqualTo(model.SearchHits[0].Address),
                "Address results navigate to the memory view, as in Forms.");

            await model.ScanCommand.ExecuteAsync(null);
            await model.FindAllProceduresCommand.ExecuteAsync(null);
            Assert.That(model.SearchHits.All(hit => hit.ProcedureId is not null), Is.True, model.Status);
            Assert.That(model.ViewSearchAsCommand.CanExecute("Code"), Is.False, "Procedure results have no renderings.");
            model.SelectedSearchItems.Clear();
            model.SelectedSearchHit = model.SearchHits[0];
            await model.OpenSearchResultCommand.ExecuteAsync(null);
            Assert.That(model.OpenDocuments.OfType<CodeDocument>().Single().OpenedProcedure!.Id, Is.EqualTo(model.SearchHits[0].ProcedureId));
            await model.SearchWhatPointsHereCommand.ExecuteAsync(null);
            Assert.That(model.SearchTitle, Does.StartWith("What points to"));
            Assert.That(model.IsCodeView, Is.True);

            await model.OpenImportsCommand.ExecuteAsync(null);
            var imports = model.OpenDocuments.OfType<ImportsDocument>().Single();
            await imports.SortCommand!.ExecuteAsync("Module");
            var modules = imports.Imports.Select(item => item.Module).ToArray();
            Assert.That(modules, Is.EqualTo(modules.Order(StringComparer.CurrentCulture).ToArray()));
            await imports.SortCommand.ExecuteAsync("Module");
            Assert.That(imports.Descending, Is.True);
            Assert.That(imports.Imports.Select(item => item.Module), Is.EqualTo(modules.Reverse()));

            await model.LoadResourcesCommand.ExecuteAsync(null);
            model.SelectedResource = model.Resources.FirstOrDefault(item => item.Type == "MANIFEST") ?? model.Resources.First();
            await model.OpenResourceCommand.ExecuteAsync(null);
            var resource = model.OpenDocuments.OfType<ResourceDocument>().Single();
            Assert.That(resource.Preview, Is.Not.Null);
            if (resource.Resource.Type == "MANIFEST")
                Assert.That(resource.IsText && resource.PreviewText!.Contains("assembly"), Is.True, resource.Description);
            Assert.That(resource.Text, Does.StartWith("00000000  "));
            var saved = Path.Combine(directory, $"resource-{Guid.NewGuid():N}.bin");
            dialogs.Files.Enqueue(saved);
            await resource.SaveCommand!.ExecuteAsync(null);
            Assert.That(new FileInfo(saved).Length, Is.EqualTo(resource.Resource.Length), model.Status);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task MemoryViewSelectionCommandsAndProcedureListWorkInTheGui()
    {
        var dialogs = new ScriptedDialogs();
        using var model = new MainViewModel(client, () => Task.FromResult<string?>(binary), dialogs: dialogs);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.ConnectAsync();
            await model.OpenCommand.ExecuteAsync(null);
            await model.ScanCommand.ExecuteAsync(null);
            Assert.That(model.SelectedSession!.AnalysisStage, Is.EqualTo(AnalysisStage.Scanned), model.Status);
            model.SelectedProcedure = model.FilteredProcedures.First();
            await model.MemoryCommand.ExecuteAsync(null);
            var document = model.OpenDocuments.OfType<MemoryDocument>().Single();
            Assert.That(document.Instructions, Is.Not.Empty);
            document.SelectedInstruction = document.Instructions.First();
            dialogs.Prompts.Enqueue("return 42");
            await document.EditAnnotationCommand!.ExecuteAsync(null);
            Assert.That(document.Instructions.First().Annotation, Is.EqualTo("return 42"), model.Status);
            document.SelectedInstruction = document.Instructions.First();
            await document.CopyInstructionCommand!.ExecuteAsync(null);
            Assert.That(dialogs.Clipboard, Does.Contain("return 42"));
            dialogs.Prompts.Enqueue("");
            await document.EditAnnotationCommand.ExecuteAsync(null);
            Assert.That(document.Instructions.First().Annotation, Is.Null, model.Status);
            Assert.That(document.ImageMap!.Segments, Is.Not.Empty);
            Assert.That(document.Visualization, Is.Not.Null);
            document.SelectRange(0, 5);
            await document.SelectCommand!.ExecuteAsync(null);
            Assert.That(document.SelectionSummary, Does.Contain("(6 bytes)"));
            await document.CopyCommand!.ExecuteAsync(null);
            Assert.That(dialogs.Clipboard, Does.Contain("B8"), model.Status);
            var start = document.SelectionStartAddress!;
            await document.MapNavigateCommand!.ExecuteAsync(new(document.Regions[0].Address, 0));
            Assert.That(document.Rows, Has.Count.GreaterThan(1), model.Status);
            dialogs.Prompts.Enqueue("i32");
            document.SelectRange(16, 16);
            await document.MarkTypeCommand!.ExecuteAsync(null);
            Assert.That(model.Status, Does.Contain("Marked"));
            var page = await client.ReadMemoryAsync(new(model.SelectedSession!.Id, document.Program.Id, document.Address, 64));
            Assert.That(page.Rows![1].Kinds![0], Is.EqualTo('d'));
            document.PcRelative = true;
            for (var i = 0; i < 100 && model.IsBusy; ++i) await Task.Delay(20);
            await document.MapNavigateCommand!.ExecuteAsync(new(start, 0));
            Assert.That(document.Address, Is.EqualTo(start));
            document.SelectedVisualizer = document.Visualizers.Single(item => item.Id == "heatmap");
            for (var i = 0; i < 100 && model.IsBusy; ++i) await Task.Delay(20);
            Assert.That(document.Visualization!.Colors, Is.Not.Empty);
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<HexViewControl>().Single().Rows, Is.SameAs(document.Rows));

            model.SortProceduresCommand.Execute("Name");
            for (var i = 0; i < 100 && model.FilteredProcedures.Count == 0; ++i) await Task.Delay(25);
            Assert.That(model.FilteredProcedures, Is.Not.Empty, model.Status);
            var procedure = model.FilteredProcedures.First();
            model.SelectedProcedure = procedure;
            await model.DebugTraceCommand.ExecuteAsync(null);
            for (var i = 0; i < 100 && !model.FilteredProcedures.Any(item => item.Id == procedure.Id && item.DebugTrace); ++i) await Task.Delay(25);
            Assert.That(model.FilteredProcedures.Single(item => item.Id == procedure.Id).DecoratedName, Does.EndWith(" (D)"), model.Status);
            dialogs.Procedure = async (user, check) =>
            {
                Assert.That((await check("int gui_edited(void)")).Name, Is.EqualTo("gui_edited"));
                return new ProcedureEdit(user.Name, "int gui_edited(void)", true, false, false, false, null);
            };
            model.SelectedProcedure = model.FilteredProcedures.Single(item => item.Id == procedure.Id);
            await model.EditProcedureCommand.ExecuteAsync(null);
            Assert.That((await client.GetProcedureUserAsync(new(model.SelectedSession!.Id, procedure.Id))).Name, Is.EqualTo("gui_edited"), model.Status);
            model.ProcedureBaseFilter = ProcedureFilter.Leaves;
            for (var i = 0; i < 100 && model.ProcedureSummary.StartsWith("Searching", StringComparison.Ordinal); ++i) await Task.Delay(25);
            Assert.That(model.FilteredProcedures.All(item => item.IsLeaf), Is.True);
        }
        finally { window.Close(); }
    }

    [Test]
    public async Task SignatureMetadataSurvivesProjectSaveAndNamesScannedProcedures()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, "call.elf");
        var pat = Path.Combine(folder, "library.pat");
        var project = Path.Combine(folder, "library.dcproject");
        WriteElf(path, [0xE8, 1, 0, 0, 0, 0xC3, 0x55, 0x48, 0x89, 0xE5, 0x31, 0xC0, 0x5D, 0xC3]);
        File.WriteAllText(pat, "554889E531C05DC3".PadRight(64, '.') + " 00 0000 0008 :0000 library_return_zero\n---\n");
        await using var manager = new SessionManager(runtime!, Path.Combine(folder, "store"));
        var session = await manager.OpenAsync(path);
        session = await manager.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, pat, true, session.Revision));
        await manager.SaveProjectAsync(new(session.Id, project, session.Revision));
        var reopened = await manager.OpenAsync(project);
        Assert.That((await manager.GetProjectDetailsAsync(new(reopened.Id))).MetadataFiles, Does.Contain(pat));
        Assert.That((await WaitAsync(manager, manager.StartScan(reopened.Id))).State, Is.EqualTo(JobState.Completed));
        Assert.That(manager.GetProcedures(new(reopened.Id)).Items.Select(p => p.Name), Does.Contain("library_return_zero"));
    }

    private static void WriteElf(string path, byte[]? code = null)
    {
        code ??= [0xB8, 42, 0, 0, 0, 0xC3];
        var bytes = new byte[120 + code.Length];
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
        code.CopyTo(bytes, 120);
        File.WriteAllBytes(path, bytes);
    }
}
