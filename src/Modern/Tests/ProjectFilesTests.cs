using Avalonia.Headless.NUnit;
using NUnit.Framework;
using Reko.Modern.Avalonia;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    [AvaloniaTest]
    public Task ProjectFilesCancelThenCreateAndReopen() => WithSharedHost(async (host, token) =>
    {
        var gui = await host.ConnectOrStartAsync(token);
        var path = Path.Combine(SharedHost.Home, "My work", "Answer.dcproject");
        string? destination = null;
        var prompts = new List<string>();
        using var model = new MainViewModel(gui, () => Task.FromResult<string?>(binary),
            chooseProjectPath: name =>
            {
                prompts.Add(name);
                return Task.FromResult(destination);
            });
        await model.ConnectAsync();
        await model.OpenCommand.ExecuteAsync(null);
        Assert.That(model.SelectedSession, Is.Null);
        Assert.That(await gui.ListSessionsAsync(token), Is.Empty);
        Assert.That(prompts, Is.EqualTo(new[] { "return42.dcproject" }));

        destination = path;
        await model.OpenDroppedFileAsync(binary);
        var session = model.SelectedSession!;
        Assert.That(session, Is.Not.Null, model.Status);
        Assert.That(session.ProjectPath, Is.EqualTo(path));
        Assert.That(File.ReadAllText(path).Replace(Path.DirectorySeparatorChar, '/'), Does.Contain("Answer.reko/01-return42.elf").And.Not.Contain(host.Store));
        Assert.That(model.ProjectNodes.Single().Title, Is.EqualTo("Answer.dcproject"));
        await model.OpenDroppedFileAsync(path);
        Assert.That(model.SelectedSession!.Id, Is.EqualTo(session.Id));
        Assert.That(prompts, Has.Count.EqualTo(2));
        Assert.That(await gui.ListSessionsAsync(token), Has.Length.EqualTo(1));
        var before = File.ReadAllText(path);
        var conflict = Assert.ThrowsAsync<HostException>(() => gui.OpenBinaryAsync(binary, token, path));
        Assert.That(conflict!.Code, Is.EqualTo("ProjectExists"));
        Assert.That(File.ReadAllText(path), Is.EqualTo(before));
        Assert.That(await gui.ListSessionsAsync(token), Has.Length.EqualTo(1));
    });

    [Test]
    public Task ProjectFilesRestoreLegacyProductsWithoutReanalysis() => WithSharedHost(async (host, token) =>
    {
        var path = Path.Combine(SharedHost.Home, "Original.dcproject");
        var gui = await host.ConnectOrStartAsync(token);
        var created = await gui.OpenBinaryAsync(binary, token, path);
        var job = await gui.WaitForJobAsync((await gui.DecompileAsync(created.Id, token)).Id, token);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var project = File.ReadAllText(path);
        var output = (await gui.ListOutputsAsync(created.Id, token)).First(o => o.Name.EndsWith(".c"));
        var file = Path.Combine(created.OutputDirectory!, "01-return42.elf", output.Name);
        var text = File.ReadAllText(file);
        Assert.That(await host.ShutdownAsync(token), Is.True);
        // Model the pre-project layout inside this test's private store.
        var old = Path.Combine(host.Store, created.Id.ToString("N"), created.Programs.Single().Id.ToString("N"));
        Directory.Move(created.OutputDirectory!, old);
        var restored = await host.ConnectOrStartAsync(token);
        Assert.That((await restored.GetSessionAsync(created.Id, token)).JobId, Is.EqualTo(job.Id));
        Assert.That(File.ReadAllText(file), Is.EqualTo(text));
        Assert.That(File.ReadAllText(path), Is.EqualTo(project));
        Assert.That(Directory.Exists(old), Is.True);
    });

    [Test]
    public Task ProjectFilesMcpOutputFollowsSaveAsAndSurvivesClose() => WithSharedHost(async (host, token) =>
    {
        var path = Path.Combine(SharedHost.Home, "Output test", "First.dcproject");
        await using var adapter = await StartAdapter(token);
        var created = await Call<SessionInfo>(adapter, "reko_open_binary", token,
            new() { ["path"] = binary, ["projectPath"] = path });
        Assert.That(created.ProjectPath, Is.EqualTo(path));
        var selected = await Call<SessionInfo>(adapter, "reko_open_binary", token, new() { ["path"] = path });
        Assert.That(selected.Id, Is.EqualTo(created.Id));
        Assert.That(File.Exists(path), Is.True);
        var gui = await host.ConnectOrStartAsync(token);
        var details = await gui.GetProjectDetailsAsync(created.Id, token);
        Assert.That(details.OutputDirectory, Is.EqualTo(Path.ChangeExtension(path, ".reko")));
        var manual = Path.Combine(details.OutputDirectory!, "01-return42.elf", "personal.c");
        File.WriteAllText(manual, "user file");
        var job = await gui.WaitForJobAsync((await gui.DecompileAsync(created.Id, token)).Id, token);
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var outputs = await gui.ListOutputsAsync(created.Id, token);
        Assert.That(outputs.Any(o => o.Name == "personal.c"), Is.False);
        var source = outputs.First(o => o.Name.EndsWith(".c"));
        var original = Path.Combine(details.OutputDirectory!, "01-return42.elf", source.Name);
        Assert.That(File.Exists(original), Is.True);
        var session = await gui.GetSessionAsync(created.Id, token);
        var second = Path.Combine(SharedHost.Home, "Second.dcproject");
        var saved = await gui.SaveProjectAsync(new(session.Id, second, session.Revision), token);
        Assert.That(File.ReadAllText(second), Does.Contain("Second.reko").And.Not.Contain("First.reko"));
        var copy = Path.Combine(Path.ChangeExtension(second, ".reko"), "01-return42.elf", source.Name);
        Assert.That(File.ReadAllText(copy), Is.EqualTo(File.ReadAllText(original)));
        await gui.CloseSessionAsync(new(session.Id, saved.Revision), token);
        Assert.That(File.Exists(copy), Is.True);
        Assert.That(File.ReadAllText(manual), Is.EqualTo("user file"));
        var reopened = await gui.OpenBinaryAsync(second, token);
        Assert.That(reopened.ProjectPath, Is.EqualTo(second));
        Assert.That(reopened.Programs.Single().Name, Is.EqualTo("return42.elf"));
    });
}
