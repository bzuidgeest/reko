using Reko.Modern.Client;
using Avalonia.Headless.NUnit;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NUnit.Framework;
using Reko.Modern.Avalonia;
using Reko.Modern.Host;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    private const string ZeroPattern = "554889E531C05DC3................................................ 00 0000 0008 :0000 library_zero\n---\n";

    [Test]
    public async Task SignatureLibrariesSurviveSaveRestoreAndRescan()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName;
        var store = Path.Combine(folder, "sessions");
        var global = Directory.CreateDirectory(Path.Combine(folder, "global")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(folder, "local")).FullName;
        var project = Path.Combine(folder, "program.dcproject");
        var input = Path.Combine(folder, "call.elf");
        WriteElf(input, [0xE8, 1, 0, 0, 0, 0xC3, 0x55, 0x48, 0x89, 0xE5, 0x31, 0xC0, 0x5D, 0xC3]);
        var file = Path.Combine(global, "runtime.PAT");
        File.WriteAllText(file, ZeroPattern);
        File.WriteAllText(Path.Combine(local, "invalid.sig"), "bad");
        Directory.CreateDirectory(Path.Combine(global, "DOS"));
        File.WriteAllText(Path.Combine(global, "DOS", "wrong.pat"), ZeroPattern.Replace("library_zero", "wrong"));
        SessionInfo session;
        await using (var manager = new SessionManager(runtime!, store))
        {
            var defaults = manager.GetSignatureDirectory();
            Assert.That(defaults.IsDefault, Is.True);
            await manager.SetSignatureDirectoryAsync(new(global, defaults.Path));
            session = await manager.OpenAsync(new OpenBinaryRequest(input, ProjectPath: project));
            session = await manager.EditLibraryAsync(new(session.Id, session.Revision, LibraryEdit.AddDirectory, local));
            var stale = Assert.ThrowsAsync<RequestException>(() =>
                manager.EditLibraryAsync(new(session.Id, session.Revision - 1, LibraryEdit.Disable, file)));
            Assert.That(stale!.Code, Is.EqualTo("StaleRevision"));
            var job = await WaitAsync(manager, manager.Start(session.Id));
            Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
            var catalog = await manager.GetLibrariesAsync(new(session.Id));
            Assert.That(catalog.Files.Single(f => f.Path == file).Matches, Is.EqualTo(1));
            Assert.That(catalog.Files.Count(f => f.Problem is not null), Is.EqualTo(2));
            Assert.That(manager.GetProcedures(new(session.Id, Filter: "library_zero")).Total, Is.EqualTo(1));
            Assert.That(manager.ListOutputs(session.Id).Any(o => o.Name.EndsWith(".c") &&
                manager.GetOutput(new(session.Id, o.Id)).Text.Contains("library_zero")), Is.True);
            session = await manager.EditLibraryAsync(new(session.Id, catalog.Revision, LibraryEdit.Disable, file));
            Assert.That((await manager.GetLibrariesAsync(new(session.Id))).NeedsRescan, Is.True);
        }
        await using (var manager = new SessionManager(runtime!, store))
        {
            Assert.That(manager.GetSignatureDirectory().Path, Is.EqualTo(global));
            await manager.SaveProjectAsync(new(session.Id, null, session.Revision));
            var xml = File.ReadAllText(project);
            Assert.That(xml, Does.Contain("<directory>local</directory>").And.Contain("runtime.PAT").And.Not.Contain("library_zero"));
            var reopened = await manager.OpenAsync(project);
            var catalog = await manager.GetLibrariesAsync(new(reopened.Id));
            Assert.That(catalog.Files.Single(f => f.Path == file).Enabled, Is.False);
            Assert.That((await WaitAsync(manager, manager.StartScan(reopened.Id))).State, Is.EqualTo(JobState.Completed));
            Assert.That(manager.GetProcedures(new(reopened.Id, Filter: "library_zero")).Total, Is.Zero);
            reopened = manager.GetSession(reopened.Id);
            reopened = await manager.EditLibraryAsync(new(reopened.Id, reopened.Revision, LibraryEdit.RemoveDirectory, local));
            reopened = await manager.EditLibraryAsync(new(reopened.Id, reopened.Revision, LibraryEdit.Enable, file));
            reopened = await manager.RestartAsync(new(reopened.Id, reopened.Revision));
            Assert.That((await WaitAsync(manager, manager.StartScan(reopened.Id))).State, Is.EqualTo(JobState.Completed));
            Assert.That(manager.GetProcedures(new(reopened.Id, Filter: "library_zero")).Total, Is.EqualTo(1));
        }
    }

    [AvaloniaTest]
    public async Task SignatureTreeShowsProjectFolderAndPerProjectToggleOverRpc()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, "answer.dcproject");
        var file = Path.Combine(folder, "demo.pat");
        File.WriteAllText(file, ZeroPattern);
        var host = new HostClient(connection, TimeSpan.FromSeconds(10));
        using var model = new MainViewModel(host, () => Task.FromResult<string?>(binary),
            chooseProjectPath: _ => Task.FromResult<string?>(path));
        await model.ConnectAsync();
        await model.OpenDroppedFileAsync(binary);
        var selected = model.SelectedSession!;
        var tree = model.ProjectNodes.Single(n => n.SessionId == selected.Id).Children.Single(n => n.Kind == "Signatures");
        Assert.That(tree.Children.Select(n => n.Title), Is.EqualTo(new[] { "Global", "Local" }));
        Assert.That(tree.Children.Last().Children.Single().Title, Does.Contain("demo.pat"));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            tree.IsExpanded = true;
            tree.Children.Last().IsExpanded = true;
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var row = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.Contains("demo.pat") == true);
            ContextMenu? opened = null;
            using var observer = MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((menu, _) => opened = menu);
            row.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = InputElement.ContextRequestedEvent });
            Assert.That(opened, Is.Not.Null);
            var disable = opened!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Disable for this project"));
            disable.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            opened.Close();
            for (int i = 0; i < 100 && model.IsBusy; ++i) await Task.Delay(20);
            Assert.That((await client.GetLibrariesAsync(selected.Id)).Files.Single(f => f.Path == file).Enabled, Is.False, model.Status);
        }
        finally { window.Close(); }
    }

    [Test]
    public async Task SignatureDiscoveryIsOptInAndRequiresAnExactPattern()
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, "discovery.dcproject");
        var input = Path.Combine(folder, "unused.elf");
        const string bytes = "554889E5B80100000083C00283E8015DC3";
        WriteElf(input, [0xC3, 0x90, .. Convert.FromHexString(bytes)]);
        File.WriteAllText(Path.Combine(folder, "unused.pat"), bytes.PadRight(64, '.') + " 00 0000 0011 :0000 unreachable\n---\n");
        await using var manager = new SessionManager(runtime!, Path.Combine(folder, "sessions"));
        var session = await manager.OpenAsync(new OpenBinaryRequest(input, ProjectPath: path));
        await WaitAsync(manager, manager.StartScan(session.Id));
        Assert.That(manager.GetProcedures(new(session.Id, Filter: "unreachable")).Total, Is.Zero);
        session = manager.GetSession(session.Id);
        session = await manager.EditLibraryAsync(new(session.Id, session.Revision, LibraryEdit.EnableDiscovery));
        session = await manager.RestartAsync(new(session.Id, session.Revision));
        var job = await WaitAsync(manager, manager.StartScan(session.Id));
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        Assert.That(manager.GetProcedures(new(session.Id, Filter: "unreachable")).Total, Is.EqualTo(1));
    }
}
