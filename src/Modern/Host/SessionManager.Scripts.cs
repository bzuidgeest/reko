using Reko.Core;
using Reko.Core.Scripts;
using Reko.Core.Services;
using Reko.Loading;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private enum ScriptChange { Add, Create, Write, Reload, Remove }

    // Replace subscriptions between phases without rebuilding the program or repeating
    // callbacks for phases that have already run. Called on the engine worker under gate.
    private SessionInfo ChangeLiveScript(Session session, string path, ScriptChange change,
        byte[]? content = null, byte[]? previous = null)
    {
        var project = EnsureEngine(session).Project;
        var scripts = project.ScriptFiles;
        var original = scripts.ToList();
        var index = original.FindIndex(s => PathComparer.Equals(s.Location.FilesystemPath, path));
        var updated = original.ToList();
        var edits = session.ProjectEdits;
        var hashes = session.InputHashes;
        var nextHashes = new Dictionary<string, string>(hashes, PathComparer);
        var nextEdits = edits;
        if (change == ScriptChange.Remove)
        {
            updated.RemoveAt(index);
            nextHashes.Remove(path);
            nextEdits = NextEdits(session, ProjectInputKind.Script, path, false);
        }
        else
        {
            content ??= File.ReadAllBytes(path);
            var hash = Hex(content);
            if (change == ScriptChange.Reload && hashes[path] == hash) return session.Info;
            var loader = session.Services!.RequireService<Loader>();
            ScriptFile script;
            try
            {
                script = session.Listener.EvaluateReplacement(() =>
                    loader.FindImageLoader<ScriptFile>(ImageLocation.FromUri(path), content));
            }
            catch (RequestException) when (change == ScriptChange.Reload)
            {
                session.ScriptWatches[path].RejectedHash = hash;
                throw;
            }
            if (index < 0)
            {
                updated.Add(script);
                nextEdits = NextEdits(session, ProjectInputKind.Script, path, true);
            }
            else updated[index] = script;
            nextHashes[path] = hash;
        }
        void Replace(List<ScriptFile> files)
        {
            foreach (var script in scripts.ToArray()) scripts.Remove(script);
            scripts.AddRange(files);
            session.Listener.BindProject(project, session.Info.Programs.ToArray());
        }
        var written = false;
        try
        {
            if (change == ScriptChange.Create)
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                written = true;
                file.Write(content!);
            }
            else if (change == ScriptChange.Write)
            {
                WriteAtomically(path, content!);
                written = true;
            }
            Replace(updated);
            session.ProjectEdits = nextEdits;
            session.InputHashes = nextHashes;
            Commit(session, change == ScriptChange.Reload ? "ScriptReloaded" : "ProjectInputsChanged");
        }
        catch
        {
            Replace(original);
            session.ProjectEdits = edits;
            session.InputHashes = hashes;
            if (written && previous is not null) WriteAtomically(path, previous);
            else if (written) File.Delete(path);
            throw;
        }
        WatchScripts(session);
        if (session.ScriptWatches.TryGetValue(path, out var watch)) watch.RejectedHash = null;
        return session.Info;
    }

    private sealed class ScriptWatch : IDisposable
    {
        private readonly FileSystemWatcher watcher;
        private readonly Timer timer;
        public string? RejectedHash { get; set; }

        public ScriptWatch(string path, Action reload)
        {
            watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            timer = new Timer(_ => reload());
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            try { watcher.EnableRaisingEvents = true; }
            catch { Dispose(); throw; }
        }

        private void Changed(object sender, FileSystemEventArgs e)
        {
            try { timer.Change(350, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            watcher.Dispose();
            timer.Dispose();
        }
    }

    private static void StopWatchingScripts(Session session)
    {
        foreach (var watch in session.ScriptWatches.Values) watch.Dispose();
        session.ScriptWatches.Clear();
    }

    // Watch only scripts in live projects. A restored session must first pass the
    // normal input hash checks when its engine is reconstructed.
    private void WatchScripts(Session session)
    {
        var paths = session.Engine!.Project.ScriptFiles.Where(s => !s.Location.HasFragments)
            .Select(s => s.Location.FilesystemPath).ToHashSet(PathComparer);
        foreach (var path in session.ScriptWatches.Keys.Where(path => !paths.Contains(path)).ToArray())
        {
            session.ScriptWatches[path].Dispose();
            session.ScriptWatches.Remove(path);
        }
        foreach (var path in paths)
        {
            if (session.ScriptWatches.ContainsKey(path)) continue;
            try
            {
                session.ScriptWatches.Add(path, new ScriptWatch(path, () =>
                    queue.Writer.TryWrite(() => ReloadExternalScript(session, path))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                session.Listener.Warn($"Cannot watch script {path}: {ex.Message}");
            }
        }
    }

    private void ReloadExternalScript(Session session, string path)
    {
        lock (gate)
        {
            if (stopping || session.Engine is null || !session.ScriptWatches.ContainsKey(path)) return;
            try
            {
                if (session.Job is { State: JobState.Queued })
                {
                    // Start already enqueued the job. Reload after its callbacks have finished.
                    queue.Writer.TryWrite(() => ReloadExternalScript(session, path));
                    return;
                }
                ChangeLiveScript(session, path, ScriptChange.Reload);
            }
            catch (Exception ex)
            {
                session.Listener.Warn($"Could not reload script {path}: {ex.Message}");
                try { Commit(session, "ScriptReloadFailed", persist: false); }
                catch (Exception error) { Console.Error.WriteLine(error); }
            }
        }
    }
}
