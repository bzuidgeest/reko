using System.Text;
using Reko.Core;
using Reko.Core.Serialization;
using Reko.Modern.Protocol;
using Reko.Signatures;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private sealed record ScannedLibrary(string Path, long Stamp, int Matches, string? Problem);
    private sealed record LibraryScan(bool Discovery, ScannedLibrary[] Files);
    private string SignatureSettingsFile => Path.Combine(outputDirectory, "signature-directory.txt");
    private string DefaultSignatureDirectory => Path.Combine(runtime.DirectoryPath, "signatures");

    public SignatureDirectory GetSignatureDirectory()
    {
        var path = File.Exists(SignatureSettingsFile) ? File.ReadAllText(SignatureSettingsFile).Trim() : "";
        return Path.IsPathFullyQualified(path) ? new(path, false) : new(DefaultSignatureDirectory, true);
    }

    public Task<SignatureDirectory> SetSignatureDirectoryAsync(SignatureDirectoryEdit edit) => OnEngine(() =>
    {
        lock (gate)
        {
            if (!PathComparer.Equals(GetSignatureDirectory().Path, edit.ExpectedPath))
                throw new RequestException("StaleRevision", "The global signature directory changed. Refresh settings.");
            var path = string.IsNullOrWhiteSpace(edit.Path) ? "" : AbsolutePath(edit.Path);
            if (path.Length > 0 && !Directory.Exists(path))
                throw new RequestException("InvalidPath", "Select an existing signature directory.");
            WriteAtomically(SignatureSettingsFile, Encoding.UTF8.GetBytes(path));
            foreach (var session in sessions.Values)
                Commit(session, "GlobalSignaturesChanged", persist: false);
            return GetSignatureDirectory();
        }
    });

    private static long Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.LastWriteTimeUtc.Ticks : 0;
    }

    private SignatureSource[] Libraries(Session session, Project project, string global)
    {
        project.SignatureDirectory = Path.GetDirectoryName(session.Info.ProjectPath!);
        return SignatureSearch.Find(project, global).ToArray();
    }

    public Task<LibraryCatalog> GetLibrariesAsync(SessionRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var project = EnsureEngine(session).Project;
        var global = GetSignatureDirectory().Path;
        var sources = Libraries(session, project, global);
        var settings = project.Signatures;
        var previous = session.LibraryScan;
        var old = (previous?.Files ?? []).ToDictionary(f => f.Path, PathComparer);
        var metadata = project.MetadataFiles.Select(m => m.Location?.FilesystemPath).OfType<string>().ToHashSet(PathComparer);
        var changed = previous?.Discovery != settings.DiscoverProcedures;
        var files = sources.Select(source =>
        {
            old.Remove(source.Path, out var result);
            var active = source.Enabled && source.Problem is null;
            var stamp = Stamp(source.Path);
            var current = active && result?.Stamp == stamp;
            if (active != (result is not null) || (active && !current)) changed = true;
            return new LibraryFile(source.Path, source.Directory, source.Global, source.Enabled,
                current ? result!.Matches : null,
                source.Problem ?? (stamp == 0 ? "File missing" : current ? result!.Problem : null), metadata.Contains(source.Path));
        }).ToArray();
        return new LibraryCatalog(session.Info.Revision, global, project.SignatureDirectory!, settings.Directories,
            files, settings.DiscoverProcedures, session.Info.AnalysisStage >= AnalysisStage.Scanned &&
            (previous is null ? settings.DiscoverProcedures || files.Any(f => f.Enabled) : changed || old.Count != 0));
    });

    public Task<SessionInfo> EditLibraryAsync(LibraryEditRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireIdle(session);
            var project = EnsureEngine(session).Project;
            var sources = Libraries(session, project, GetSignatureDirectory().Path);
            var old = project.Signatures;
            var settings = new SignatureSettings
            {
                Directories = old.Directories, Files = old.Files, Disabled = old.Disabled,
                DiscoverProcedures = old.DiscoverProcedures
            };
            var path = request.Action is LibraryEdit.EnableDiscovery or LibraryEdit.DisableDiscovery
                ? "" : Path.TrimEndingDirectorySeparator(AbsolutePath(request.Path));
            var source = sources.FirstOrDefault(s => PathComparer.Equals(s.Path, path));
            string[] Without(string[] paths) => paths.Where(p => !PathComparer.Equals(p, path)).ToArray();
            switch (request.Action)
            {
            case LibraryEdit.AddDirectory when Directory.Exists(path) &&
                    !settings.Directories.Contains(path, PathComparer) && !PathComparer.Equals(path, project.SignatureDirectory):
                settings.Directories = [.. settings.Directories, path];
                break;
            case LibraryEdit.RemoveDirectory when settings.Directories.Contains(path, PathComparer):
                settings.Directories = Without(settings.Directories);
                break;
            case LibraryEdit.AddFile when File.Exists(path) && source is null &&
                    Path.GetExtension(path).ToLowerInvariant() is ".sig" or ".pat":
                settings.Files = [.. settings.Files, path];
                settings.Disabled = Without(settings.Disabled);
                break;
            case LibraryEdit.RemoveFile when settings.Files.Contains(path, PathComparer):
                settings.Files = Without(settings.Files);
                settings.Disabled = Without(settings.Disabled);
                break;
            case LibraryEdit.Enable when source is not null:
                settings.Disabled = Without(settings.Disabled);
                break;
            case LibraryEdit.Disable when source is not null:
                settings.Disabled = [.. Without(settings.Disabled), path];
                break;
            case LibraryEdit.EnableDiscovery:
            case LibraryEdit.DisableDiscovery:
                settings.DiscoverProcedures = request.Action == LibraryEdit.EnableDiscovery;
                break;
            default:
                throw new RequestException("InvalidSignatureInput", "Check the path, file type and whether it is already included.");
            }
            var previous = session.LibrarySettings;
            project.Signatures = session.LibrarySettings = settings;
            try { Commit(session, "SignaturesChanged"); }
            catch
            {
                session.LibrarySettings = previous;
                project.Signatures = old;
                throw;
            }
            return session.Info;
        }
    });

    // Rebuilding a cached session must use its last scan, even if the user
    // has already selected a different set of libraries for the next run.
    private void ScanWithLibraries(Session session, Decompiler engine)
    {
        var project = engine.Project;
        var saved = project.Signatures.DiscoverProcedures;
        var replay = session.Info.AnalysisStage >= AnalysisStage.Scanned;
        var previous = session.LibraryScan;
        var inputs = replay ? previous?.Files ?? [] :
            Libraries(session, project, GetSignatureDirectory().Path)
                .Where(f => f.Enabled && f.Problem is null)
                .Select(f => new ScannedLibrary(f.Path, Stamp(f.Path), 0, null)).ToArray();
        if (replay && inputs.Any(f => Stamp(f.Path) != f.Stamp))
            throw new RequestException("InputChanged", "Signature files changed. Restart analysis to use the current libraries.");
        engine.SignatureFiles = inputs.Select(f => f.Path).ToArray();
        try
        {
            if (replay) project.Signatures.DiscoverProcedures = previous?.Discovery ?? false;
            engine.ScanPrograms();
            if (!replay)
                session.LibraryScan = new(saved, inputs.Select(file =>
                {
                    var (count, error) = engine.SignatureResults[file.Path];
                    return file with { Matches = count, Problem = error };
                }).ToArray());
        }
        finally { project.Signatures.DiscoverProcedures = saved; }
    }
}
