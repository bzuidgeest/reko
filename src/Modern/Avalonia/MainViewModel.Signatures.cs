using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed partial class MainViewModel
{
    internal Task<SignatureDirectory> GetSignatureDirectoryAsync() => client.GetSignatureDirectoryAsync(token);

    internal Task SetSignatureDirectoryAsync(string path, string expected) => ExecuteAsync(async () =>
    {
        await client.SetSignatureDirectoryAsync(new(path, expected), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = "Global signature folder updated. Reanalyze existing projects to apply changes.";
    }, busy: true);

    private void ShowLibraries(ProjectNode root, LibraryCatalog catalog)
    {
        var old = root.Children.FirstOrDefault(n => n.Kind == "Signatures");
        var expanded = old is null ? [] : Descendants(old).Where(n => n.IsExpanded)
            .Select(n => (n.Kind, n.ToolTip)).ToHashSet();
        if (old is not null) root.Children.Remove(old);
        ProjectNode Add(ProjectNode parent, string title, string kind, string? tip, object? item = null)
        {
            var node = new ProjectNode
            {
                Title = title, Kind = kind, ToolTip = tip, Item = item, SessionId = root.SessionId,
                IsExpanded = expanded.Contains((kind, tip))
            };
            parent.Children.Add(node);
            return node;
        }

        string summary = catalog.NeedsRescan ? " • reanalysis needed" : catalog.Files.Length == 0 ? " • no files" : "";
        var group = Add(root, "Signatures" + summary, "Signatures",
            "Right-click to manage FLIRT libraries or reanalyze this project.", catalog);
        group.IsExpanded = old?.IsExpanded ?? false;
        var global = Add(group, "Global", "SignatureGlobal", catalog.GlobalDirectory);
        var local = Add(group, "Local", "SignatureLocal", catalog.ProjectDirectory);
        void Files(ProjectNode parent, IEnumerable<LibraryFile> files, string? folder)
        {
            foreach (var file in files)
            {
                string label = folder is null ? Path.GetFileName(file.Path) : Path.GetRelativePath(folder, file.Path);
                string status = !file.Enabled ? "disabled" : file.Problem ??
                    (file.Matches is int count ? $"{count} matched" : "pending scan");
                Add(parent, $"{label} • {status}", "SignatureFile", $"{file.Path}\n{status}", file);
            }
        }
        Files(global, catalog.Files.Where(f => f.Global), catalog.GlobalDirectory);
        Files(local, catalog.Files.Where(f => !f.Global && (f.Directory is null || f.Directory == catalog.ProjectDirectory)), null);
        foreach (var path in catalog.ExtraDirectories)
        {
            var directory = Add(local, path, "SignatureDirectory", path, path);
            Files(directory, catalog.Files.Where(f => !f.Global && f.Directory == path), path);
        }
    }

    internal IEnumerable<(string Title, Func<Task> Run)> LibraryActions(ProjectNode node)
    {
        if (SelectedSession is not { } session || session.Id != node.SessionId) yield break;
        if (node.Item is LibraryFile library)
        {
            yield return (library.Enabled ? "Disable for this project" : "Enable for this project",
                () => EditLibraryAsync(session, library.Enabled ? LibraryEdit.Disable : LibraryEdit.Enable, library.Path));
            if (library.Metadata && session.JobId is null)
                yield return ("Remove metadata reference", () => ExecuteAsync(async () =>
                {
                    await client.EditProjectInputAsync(new(session.Id, ProjectInputKind.Metadata, library.Path, false, session.Revision), token);
                    await ApplyStateAsync(await client.GetStateAsync(token));
                }, busy: true));
            else if (!library.Metadata && library.Directory is null)
                yield return ("Remove file from project", () => EditLibraryAsync(session, LibraryEdit.RemoveFile, library.Path));
        }
        if (node.Kind == "SignatureDirectory")
            yield return ("Remove signature folder", () => EditLibraryAsync(session, LibraryEdit.RemoveDirectory, (string)node.Item!));
        if (node.Kind is "Signatures" or "SignatureLocal")
        {
            yield return ("Add local signature folder…", () => EditLibraryAsync(session, LibraryEdit.AddDirectory));
            yield return ("Add signature file…", () => EditLibraryAsync(session, LibraryEdit.AddFile));
        }
        if (node.Item is LibraryCatalog catalog)
            yield return (catalog.DiscoverProcedures ? "Disable procedure discovery" : "Discover procedures from exact patterns",
                () => EditLibraryAsync(session, catalog.DiscoverProcedures ? LibraryEdit.DisableDiscovery : LibraryEdit.EnableDiscovery));
        yield return ("Refresh signature files", () => ExecuteAsync(async () =>
        {
            var libraries = await client.GetLibrariesAsync(session.Id, token);
            if (SelectedSession?.Id == session.Id && libraries.Revision == SelectedSession.Revision)
                ShowLibraries(ProjectNodes.First(n => n.SessionId == session.Id), libraries);
        }, busy: true));
        yield return ("Apply signatures and reanalyze…", () => ExecuteAsync(async () =>
        {
            if (SelectedSession?.Id != session.Id) return;
            if (session.JobId is not null)
            {
                if (await Dialogs.ConfirmAsync("Reanalyze project",
                    "Replace the current analysis for all clients and run again with the selected signatures? Project edits are kept.") != ConfirmResult.Yes)
                    return;
                await RestartAsync();
            }
            await DecompileAsync();
        }, busy: true));
    }

    private Task EditLibraryAsync(SessionInfo session, LibraryEdit action, string? path = null) => ExecuteAsync(async () =>
    {
        if (action == LibraryEdit.AddDirectory)
            path = await Dialogs.ChooseFolderAsync("Add a local signature folder");
        if (action == LibraryEdit.AddFile)
            path = await Dialogs.ChooseOpenFileAsync("Add a FLIRT signature file (.pat or .sig)");
        if (path is null && action is LibraryEdit.AddDirectory or LibraryEdit.AddFile) return;
        await client.EditLibraryAsync(new(session.Id, session.Revision, action, path), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = session.JobId is null ? "Signature settings changed. Save the project and run analysis."
            : "Signature settings changed. Save the project and choose Apply signatures and reanalyze.";
        AppendActivity(Status);
    }, busy: true);
}
