using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Reko.Analysis;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Loading;
using Reko.Core.Memory;
using Reko.Core.Collections;
using Reko.Core.Output;
using Reko.Core.Serialization;
using Reko.Core.Services;
using Reko.Core.Types;
using Reko.Loading;
using Reko.Modern.Protocol;
using Reko.Scanning;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private const int MaximumTextFileLength = 4 * 1024 * 1024;
    private static readonly HeuristicInfo[] KnownHeuristics =
    [
        new(ScannerHeuristics.Shingle, "Shingle heuristic",
            "Tries to discover basic blocks of executable code in regions not reached by ordinary recursive scanning.", false),
        new(ScannerHeuristics.UserMode, "Only allow user mode instructions",
            "Treats privileged or system instructions as invalid when scanning.", false),
        new(ScannerHeuristics.Unlikely, "Treat 'unlikely' instructions as invalid",
            "Treats validly decoded machine instructions as invalid if they are considered unlikely.", false),
        new(AnalysisHeuristics.AggressiveBranchRemoval, "Aggressive branch removal",
            "Aggressively removes branches if their predicates are constant.", true),
        new(AnalysisHeuristics.CallsRespectABI, "Assume calls to unknown procedures respect the ABI",
            "Assumes that external or indirect calls to unknown procedures respect the platform's standard ABI.", true),
    ];
    private AssemblerCatalog? assemblers;

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class OverlayLoader(IServiceProvider services, IReadOnlyDictionary<string, byte[]> overlay) : Loader(services)
    {
        public override byte[] LoadFileBytes(string filepath) =>
            overlay.TryGetValue(Path.GetFullPath(filepath), out var bytes) ? bytes : base.LoadFileBytes(filepath);
    }

    private static void RequireEditable(Session session, string what)
    {
        if (session.Job is not null)
            throw new RequestException("AnalysisStarted", $"{what} can only be changed before analysis starts.");
    }

    private static string AbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new RequestException("InvalidPath", "Specify an absolute local path.");
        return Path.GetFullPath(path);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void WriteAtomically(string path, byte[] bytes, bool overwrite = true)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool TryReadProject(byte[] bytes, [NotNullWhen(true)] out Project_v5? project)
    {
        project = null;
        if (bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("<?xml"u8))
            return false;
        try
        {
            foreach (var (type, ns) in new[] { (typeof(Project_v5), SerializedLibrary.Namespace_v5), (typeof(Project_v4), SerializedLibrary.Namespace_v4) })
            {
                using var reader = new XmlTextReader(new MemoryStream(bytes));
                var serializer = SerializedLibrary.CreateSerializer(type, ns);
                if (!serializer.CanDeserialize(reader))
                    continue;
                var value = serializer.Deserialize(reader);
                project = value as Project_v5 ?? ProjectVersionMigrator.MigrateProject((Project_v4) value!);
                return true;
            }
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException) { }
        return false;
    }

    // Applies input edits to the serialized project so the engine loads exactly the edited project:
    // removed scripts and metadata are never evaluated, and added scripts receive normal load events.
    private static byte[] EditProjectFile(byte[] bytes, string projectPath, IReadOnlyList<ProjectInputEdit> edits)
    {
        if (!TryReadProject(bytes, out var project))
            throw new RequestException("InputChanged", "The project file can no longer be read.");
        var comparer = PathComparer;
        var projectLocation = ImageLocation.FromUri(projectPath);
        var directory = Path.GetDirectoryName(projectPath)!;
        foreach (var edit in edits)
        {
            bool Matches(string? location, string? filename) =>
                (location ?? filename) is { } value
                && ProjectPersister.ConvertToAbsoluteLocation(projectLocation, value) is { } absolute
                && comparer.Equals(Path.GetFullPath(absolute.FilesystemPath), edit.Path);
            var relative = Path.GetRelativePath(directory, edit.Path);
            int RemoveProgram()
            {
                int index = project.InputFiles.FindIndex(item => Matches(item.Location, item.Filename));
                if (index < 0)
                    return project.AssemblerFiles.RemoveAll(item => Matches(null, item.Filename));
                project.InputFiles.RemoveAt(index);
                foreach (var source in project.AssemblerFiles)
                    if (source.BeforeInput > index) --source.BeforeInput;
                return 1;
            }
            var changed = (edit.Kind, edit.Add) switch
            {
                (ProjectInputKind.Binary, false) => RemoveProgram(),
                (ProjectInputKind.Metadata, false) => project.MetadataFiles.RemoveAll(item => Matches(item.Location, item.Filename)),
                (ProjectInputKind.Script, false) => project.ScriptFiles.RemoveAll(item => Matches(item.Location, item.Filename)),
                (ProjectInputKind.Binary, true) => Add(project.InputFiles, new DecompilerInput_v5 { Location = relative }),
                (ProjectInputKind.Metadata, true) => Add(project.MetadataFiles, new MetadataFile_v3 { Location = relative }),
                (ProjectInputKind.Script, true) => Add(project.ScriptFiles, new ScriptFile_v5 { Location = relative }),
                _ => throw new RequestException("InvalidProjectInput", "Unknown project input kind.")
            };
            if (changed == 0)
                throw new RequestException("InputChanged", $"Removed input is no longer in the project file: {edit.Path}");
        }
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
            SerializedLibrary.CreateSerializer_v5(typeof(Project_v5)).Serialize(writer, project);
        return stream.ToArray();

        static int Add<T>(List<T> items, T item)
        {
            items.Add(item);
            return 1;
        }
    }

    private static ProjectInputEdit[] NextEdits(Session session, ProjectInputKind kind, string path, bool add)
    {
        var previous = session.ProjectEdits.FirstOrDefault(edit => edit.Kind == kind && PathComparer.Equals(edit.Path, path));
        var edits = session.ProjectEdits.Where(edit => edit != previous).ToList();
        if (previous is null)
            edits.Add(new(kind, path, add));
        return edits.ToArray();
    }

    // Builds a replacement engine for a pre-analysis edit and swaps it in only if it loads and commits.
    private SessionInfo Rebuild(Session session, string kind, Action<Session> configure,
        IReadOnlyDictionary<string, byte[]>? overrides = null, Action? persistFiles = null, Action? restoreFiles = null,
        bool remapProgramsByPath = false)
    {
        var engine = EnsureEngine(session);
        Dictionary<string, Guid>? ids = null;
        if (remapProgramsByPath)
        {
            var paths = engine.Project.Programs.Select(program => program.Location.FilesystemPath).ToArray();
            if (paths.Distinct(PathComparer).Count() != paths.Length)
                throw new RequestException("AmbiguousProjectInput", "Project input editing requires unique program paths.");
            ids = paths.Select((path, index) => (path, session.Info.Programs[index].Id))
                .ToDictionary(item => item.path, item => item.Id, PathComparer);
        }
        var candidate = new Session(session.Info, session.Request)
        {
            IsCandidate = true,
            AnalysisOptions = session.AnalysisOptions,
            InputHashes = new(session.InputHashes, PathComparer),
            LibrarySettings = session.LibrarySettings,
            ProjectEdits = session.ProjectEdits.ToArray(),
            ProgramPropertyEdits = new(session.ProgramPropertyEdits),
            ProcedureAssumptions = new(session.ProcedureAssumptions),
            ProcedureSignatures = new(session.ProcedureSignatures),
            StagedEdits = session.StagedEdits.ToList(),
            RebuildProgramIds = ids
        };
        configure(candidate);
        EnsureEngine(candidate, overrides);
        try { persistFiles?.Invoke(); }
        catch
        {
            candidate.Services?.Dispose();
            throw;
        }
        var oldServices = session.Services;
        var oldListener = session.Listener;
        var oldInfo = session.Info;
        var oldHashes = session.InputHashes;
        var oldEdits = session.ProjectEdits;
        var oldProperties = session.ProgramPropertyEdits;
        try
        {
            session.Engine = candidate.Engine;
            session.Services = candidate.Services;
            session.Listener = candidate.Listener;
            session.Info = candidate.Info;
            session.InputHashes = candidate.InputHashes;
            session.ProjectEdits = candidate.ProjectEdits;
            session.ProgramPropertyEdits = candidate.ProgramPropertyEdits;
            Commit(session, kind);
        }
        catch
        {
            session.Engine = engine;
            session.Services = oldServices;
            session.Listener = oldListener;
            session.Info = oldInfo;
            session.InputHashes = oldHashes;
            session.ProjectEdits = oldEdits;
            session.ProgramPropertyEdits = oldProperties;
            candidate.Services?.Dispose();
            restoreFiles?.Invoke();
            throw;
        }
        oldServices?.Dispose();
        WatchScripts(session);
        return session.Info;
    }

    public Task<SessionInfo> EditProjectInputAsync(ProjectInputRequest request) => OnEngine(() =>
    {
        if (!Enum.IsDefined(request.Kind))
            throw new RequestException("InvalidProjectInput", "Specify an input kind and an absolute local path.");
        var path = AbsolutePath(request.Path);
        var comparer = PathComparer;
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            if (request.Kind == ProjectInputKind.Script) RequireIdle(session);
            else RequireEditable(session, "Project inputs");
            var engine = EnsureEngine(session);
            var binaries = engine.Project.Programs.Select(program => program.Location.FilesystemPath).ToArray();
            var metadata = engine.Project.MetadataFiles.Select(file => file.Location?.FilesystemPath).OfType<string>().ToArray();
            var scripts = engine.Project.ScriptFiles.Select(file => file.Location.FilesystemPath).ToArray();
            var all = binaries.Concat(metadata).Concat(scripts).ToArray();
            if (all.Distinct(comparer).Count() != all.Length)
                throw new RequestException("AmbiguousProjectInput", "Project input editing requires unique file paths.");
            var selected = request.Kind switch
            {
                ProjectInputKind.Binary => binaries,
                ProjectInputKind.Metadata => metadata,
                _ => scripts
            };
            if (request.Add && all.Contains(path, comparer))
                throw new RequestException("DuplicateProjectInput", "This file is already in the project.");
            if (!request.Add && !selected.Contains(path, comparer))
                throw new RequestException("UnknownProjectInput", "This file is not in the project.");
            if (!request.Add && request.Kind == ProjectInputKind.Binary && binaries.Length == 1)
                throw new RequestException("InvalidProject", "A project must contain at least one program.");
            if (request.Add && !File.Exists(path))
                throw new RequestException("InvalidPath", "The project input does not exist.");
            if (request.Kind == ProjectInputKind.Script && session.Job is not null)
                return ChangeLiveScript(session, path, request.Add ? ScriptChange.Add : ScriptChange.Remove);
            var edits = NextEdits(session, request.Kind, path, request.Add);
            return Rebuild(session, "ProjectInputsChanged", candidate => candidate.ProjectEdits = edits, remapProgramsByPath: true);
        }
    });

    public Task<SessionInfo> CreateScriptAsync(NewScriptRequest request) => OnEngine(() =>
    {
        var path = AbsolutePath(request.Path);
        if (!string.Equals(Path.GetExtension(path), ".py", StringComparison.OrdinalIgnoreCase))
            throw new RequestException("InvalidPath", "New scripts are Python files; use the .py extension.");
        if (File.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new RequestException("InvalidPath", "Choose a new file in an existing directory.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireIdle(session);
            EnsureEngine(session);
            var template = File.ReadAllBytes(session.Services!.RequireService<IConfigurationService>()
                .GetInstallationRelativePath("Python", "_new_script_template.py"));
            if (session.Job is not null)
                return ChangeLiveScript(session, path, ScriptChange.Create, template);
            var edits = NextEdits(session, ProjectInputKind.Script, path, add: true);
            var created = false;
            return Rebuild(session, "ProjectInputsChanged", candidate => candidate.ProjectEdits = edits,
                new Dictionary<string, byte[]>(PathComparer) { [path] = template },
                () =>
                {
                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                        file.Write(template);
                    created = true;
                },
                () => { if (created) File.Delete(path); },
                remapProgramsByPath: true);
        }
    });

    public Task<ProjectFileText> ReadProjectFileAsync(ProjectFileRequest request) => OnEngine(() =>
    {
        var path = AbsolutePath(request.Path);
        var session = FindSession(request.SessionId);
        var engine = EnsureEngine(session);
        var files = engine.Project.ScriptFiles.Select(file => file.Location.FilesystemPath)
            .Concat(engine.Project.MetadataFiles.Select(file => file.Location?.FilesystemPath).OfType<string>());
        if (!files.Contains(path, PathComparer))
            throw new RequestException("UnknownProjectInput", "Only the project's script and metadata files can be read.");
        if (new FileInfo(path).Length > MaximumTextFileLength)
            throw new RequestException("FileTooLarge", "Project files larger than 4 MiB cannot be opened as text.");
        lock (gate) return new ProjectFileText(path, File.ReadAllText(path), session.Info.Revision);
    });

    public Task<SessionInfo> WriteScriptAsync(WriteScriptRequest request) => OnEngine(() =>
    {
        var path = AbsolutePath(request.Path);
        if (request.Text is null || request.Text.Length > MaximumTextFileLength)
            throw new RequestException("FileTooLarge", "Scripts are limited to 4 MiB of text.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireIdle(session);
            var engine = EnsureEngine(session);
            if (!engine.Project.ScriptFiles.Any(file => PathComparer.Equals(file.Location.FilesystemPath, path)))
                throw new RequestException("UnknownProjectInput", "This file is not a script in the project.");
            var bytes = new UTF8Encoding(false).GetBytes(request.Text);
            if (bytes.Length > MaximumTextFileLength)
                throw new RequestException("FileTooLarge", "Scripts are limited to 4 MiB of UTF-8 text.");
            var previous = File.ReadAllBytes(path);
            var previousHash = Hex(previous);
            if (previousHash != session.InputHashes[path] && previousHash != session.ScriptWatches.GetValueOrDefault(path)?.RejectedHash)
                throw new RequestException("InputChanged", "The script changed on disk. Reload it before saving.");
            if (session.Job is not null)
                return ChangeLiveScript(session, path, ScriptChange.Write, bytes, previous);
            return Rebuild(session, "ProjectInputsChanged", candidate => candidate.InputHashes[path] = Hex(bytes),
                new Dictionary<string, byte[]>(PathComparer) { [path] = bytes },
                () => WriteAtomically(path, bytes), () => WriteAtomically(path, previous));
        }
    });

    public Task<SavedProject> SaveProjectAsync(SaveProjectRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        string path;
        bool inPlace;
        lock (gate)
        {
            path = ProjectFilePath(request.Path ?? session.Info.ProjectPath
                ?? throw new RequestException("NoProjectPath", "Choose a project file name with Save As."));
            CheckRevision(session, request.ExpectedRevision);
            inPlace = PathComparer.Equals(path, session.Request.Path);
            if (sessions.Values.Any(item => (item != session || !inPlace) && item.InputHashes.ContainsKey(path)))
                throw new RequestException("InputInUse", "Save to a new project file, not an input referenced by another open session.");
        }
        var engine = session.Info.AnalysisStage switch
        {
            AnalysisStage.Completed => EnsureAnalyzed(session),
            AnalysisStage.Analyzed => EnsureFlowed(session),
            AnalysisStage.Scanned => EnsureScanned(session),
            _ => EnsureEngine(session)
        };
        var services = session.Services ?? throw new InvalidOperationException("The session engine has no services.");
        lock (gate)
        {
            var previousFile = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var previousInfo = session.Info;
            var previousHashes = session.InputHashes;
            var previousEdits = session.ProjectEdits;
            var destination = session.Info with { ProjectPath = path };
            var written = false;
            try
            {
                ConfigureOutputs(destination, engine.Project, services);
                var bytes = SerializeProject(session, path);
                WriteAtomically(path, bytes);
                written = true;
                if (!PathComparer.Equals(path, previousInfo.ProjectPath))
                {
                    foreach (var (output, text) in session.Outputs.Values)
                    {
                        var program = FindProgram(session, engine, output.ProgramId);
                        WriteAtomically(Path.Combine(program.SourceDirectory, Path.GetFileName(output.Name)), Encoding.UTF8.GetBytes(text));
                    }
                }
                if (inPlace)
                {
                    session.InputHashes = new(session.InputHashes, PathComparer) { [path] = Hex(bytes) };
                    session.ProjectEdits = [];
                }
                session.Info = destination;
                Commit(session, "ProjectSaved");
            }
            catch
            {
                session.Info = previousInfo;
                session.InputHashes = previousHashes;
                session.ProjectEdits = previousEdits;
                if (written)
                {
                    if (previousFile is not null) WriteAtomically(path, previousFile);
                    else File.Delete(path);
                }
                ConfigureOutputs(previousInfo, engine.Project, services);
                throw;
            }
            return new SavedProject(path, session.Info.Revision);
        }
    });

    public Task<SessionInfo> CloseSessionAsync(CloseSessionRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            if (session.Job is { State: JobState.Queued or JobState.Running })
                throw new RequestException("AnalysisRunning", "Cancel the running analysis before closing the project.");
            var directory = Path.Combine(outputDirectory, session.Info.Id.ToString("N"));
            var manifest = Path.Combine(directory, "session.json");
            if (File.Exists(manifest)) File.Delete(manifest);
            sessions.TryRemove(session.Info.Id, out _);
            StopWatchingScripts(session);
            foreach (var job in jobs.Values.Where(job => job.Session == session).ToArray())
                if (jobs.TryRemove(job.Id, out _)) job.Cancellation.Dispose();
            Publish(session, "SessionClosed");
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Closed session {session.Info.Id}, but its cached files could not be deleted: {exception.Message}");
            }
        }
        session.Services?.Dispose();
        return session.Info;
    });

    public Task<AssemblerCatalog> GetAssemblersAsync() => OnEngine(() =>
    {
        if (assemblers is { } cached)
            return cached;
        using var services = CreateServices(new EngineListener());
        var configuration = services.RequireService<IConfigurationService>();
        var names = new List<string>();
        foreach (var name in configuration.GetArchitectures().Select(item => item.Name).OfType<string>())
        {
            try
            {
                configuration.GetArchitecture(name)?.CreateAssembler(null);
                names.Add(name);
            }
            catch (Exception exception) when (exception is NotSupportedException or NotImplementedException) { }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Architecture {name} could not be probed for an assembler: {exception.Message}");
            }
        }
        return assemblers = new AssemblerCatalog(names.Order(StringComparer.Ordinal).ToArray());
    });

    public Task<ProgramProperties> GetProgramPropertiesAsync(ProgramPropertiesRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var engine = EnsureEngine(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var configuration = session.Services!.RequireService<IConfigurationService>();
        var platforms = configuration.GetEnvironments().Select(item => item.Name).OfType<string>()
            .Append(program.Platform.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        var script = program.User.OnLoadedScript;
        var processor = DescribeProcessor(configuration.GetArchitectures().FirstOrDefault(a => a.Name == program.Architecture.Name));
        var platformSettings = DescribePlatforms(configuration);
        var edit = session.ProgramPropertyEdits.GetValueOrDefault(request.ProgramId);
        var raw = session.Info.Programs[0].Id == request.ProgramId ? session.Request.Raw : null;
        var processorOptions = ReadOptions(processor.Options, processor.Options.Count == 0 ? null : program.Architecture.SaveUserOptions(),
            edit?.ProcessorOptions ?? raw?.ProcessorOptions);
        var platformOptions = ReadOptions(platformSettings.GetValueOrDefault(program.Platform.Name) ?? [],
            program.Platform.SaveUserOptions(), edit?.PlatformOptions ?? (raw?.Platform == program.Platform.Name ? raw.PlatformOptions : null));
        lock (gate)
            return new ProgramProperties(request.ProgramId, program.Name, program.Location.FilesystemPath,
                program.Architecture.Name, program.Architecture.Description ?? program.Architecture.Name,
                program.Platform.Name, program.Platform.Description ?? program.Platform.Name, program.User.OutputFilePolicy,
                program.User.Heuristics.Order(StringComparer.Ordinal).ToArray(), script?.Enabled ?? false, script?.Script,
                platforms, KnownHeuristics, session.Info.Revision, program.TextEncoding.WebName,
                program.Architectures.Keys.Order(StringComparer.Ordinal).ToArray(), processor, platformSettings,
                processorOptions, platformOptions, new(program.User.ShowAddressesInDisassembly,
                    program.User.ShowBytesInDisassembly, program.User.RenderInstructionsCanonically));
    });

    public Task<SessionInfo> SetOnLoadScriptAsync(SetOnLoadScriptRequest request) => OnEngine(() =>
    {
        if (request.Script?.Length > MaximumTextFileLength)
            throw new RequestException("FileTooLarge", "The on-load script is limited to 4 MiB.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireIdle(session);
            var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
            var previous = session.ProgramPropertyEdits.GetValueOrDefault(request.ProgramId);
            var settings = previous ?? new ProgramPropertyEdit(program.Platform.Name, program.User.OutputFilePolicy,
                program.User.Heuristics.ToArray(), false, null);
            var old = program.User.OnLoadedScript;
            session.ProgramPropertyEdits[request.ProgramId] = settings with
            {
                OnLoadScriptEnabled = request.Enabled, OnLoadScript = request.Script
            };
            SetOnLoadScript(program, request.Enabled, request.Script);
            try { Commit(session, "ProgramPropertiesChanged"); }
            catch
            {
                if (previous is null) session.ProgramPropertyEdits.Remove(request.ProgramId);
                else session.ProgramPropertyEdits[request.ProgramId] = previous;
                program.User.OnLoadedScript = old;
                throw;
            }
            return session.Info;
        }
    });

    public Task<SessionInfo> SetProgramPropertiesAsync(SetProgramPropertiesRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Platform) || request.Heuristics is null
            || request.Heuristics.Any(id => !KnownHeuristics.Any(item => item.Id == id))
            || request.OutputFilePolicy is not (null or Reko.Core.Program.SegmentFilePolicy or Reko.Core.Program.SingleFilePolicy)
            || request.OnLoadScript?.Length > MaximumTextFileLength)
            throw new RequestException("InvalidProgramProperties", "Use a known platform, heuristics and output file policy, and a script of at most 4 MiB.");
        var session = FindSession(request.SessionId);
        lock (gate)
        {
            CheckRevision(session, request.ExpectedRevision);
            RequireEditable(session, "Program properties");
            var engine = EnsureEngine(session);
            var program = FindProgram(session, engine, request.ProgramId);
            if (request.Platform != program.Platform.Name
                && !session.Services!.RequireService<IConfigurationService>().GetEnvironments().Any(item => item.Name == request.Platform))
                throw new RequestException("UnknownPlatform", $"Unknown platform: {request.Platform}.");
            var configuration = session.Services!.RequireService<IConfigurationService>();
            var processor = DescribeProcessor(configuration.GetArchitectures().FirstOrDefault(a => a.Name == program.Architecture.Name));
            var platform = DescribePlatforms(configuration).GetValueOrDefault(request.Platform) ?? [];
            var previous = session.ProgramPropertyEdits.GetValueOrDefault(request.ProgramId);
            var processorOptions = ValidateOptions(processor.Options, request.ProcessorOptions) ?? previous?.ProcessorOptions;
            var platformOptions = ValidateOptions(platform, request.PlatformOptions)
                ?? (previous?.Platform == request.Platform ? previous.PlatformOptions : null);
            var edit = new ProgramPropertyEdit(request.Platform, request.OutputFilePolicy,
                request.Heuristics.Distinct().Order(StringComparer.Ordinal).ToArray(), request.OnLoadScriptEnabled, request.OnLoadScript,
                processorOptions, platformOptions, request.AssemblyOutput ?? previous?.AssemblyOutput);
            return Rebuild(session, "ProgramPropertiesChanged", candidate => candidate.ProgramPropertyEdits[request.ProgramId] = edit);
        }
    });

    private static void ApplyProgramProperties(IServiceProvider services, Loader loader, Project project,
        Reko.Core.Program program, ProgramPropertyEdit edit)
    {
        if (edit.ProcessorOptions is { Count: > 0 })
            program.Architecture.LoadUserOptions(EngineOptions(edit.ProcessorOptions, program.Architecture.SaveUserOptions()));
        if (edit.Platform != program.Platform.Name)
        {
            var definition = services.RequireService<IConfigurationService>().GetEnvironments()
                .FirstOrDefault(item => item.Name == edit.Platform)
                ?? throw new RequestException("UnknownPlatform", $"Unknown platform: {edit.Platform}.");
            var platform = definition.Load(services, program.Architecture);
            var library = platform.CreateMetadata();
            foreach (var metadata in project.MetadataFiles.Select(file => file.Location).OfType<ImageLocation>())
                library = loader.LoadMetadata(metadata, platform, library)
                    ?? throw new RequestException("UnsupportedInput", $"No metadata loader recognizes {metadata}.");
            program.Platform = platform;
            program.EnvironmentMetadata = library;
        }
        if (edit.PlatformOptions is { Count: > 0 })
            program.Platform.LoadUserOptions(EngineOptions(edit.PlatformOptions, program.Platform.SaveUserOptions()));
        if (edit.AssemblyOutput is { } output)
        {
            program.User.ShowAddressesInDisassembly = output.ShowAddresses;
            program.User.ShowBytesInDisassembly = output.ShowBytes;
            program.User.RenderInstructionsCanonically = output.RenderCanonically;
        }
        program.User.Environment = edit.Platform;
        program.User.OutputFilePolicy = edit.OutputFilePolicy;
        program.User.Heuristics.Clear();
        foreach (var heuristic in edit.Heuristics) program.User.Heuristics.Add(heuristic);
        SetOnLoadScript(program, edit.OnLoadScriptEnabled, edit.OnLoadScript);
    }

    private static void SetOnLoadScript(Reko.Core.Program program, bool enabled, string? text)
    {
        var old = program.User.OnLoadedScript;
        program.User.OnLoadedScript = !enabled && string.IsNullOrEmpty(text) ? null : new Script_v2
        {
            Enabled = enabled, Script = text, Interpreter = old?.Interpreter, ArchitectureId = old?.ArchitectureId
        };
    }

    private Decompiler EnsureCurrentStage(Session session) => session.Info.AnalysisStage switch
    {
        AnalysisStage.Completed => EnsureAnalyzed(session),
        AnalysisStage.Analyzed => EnsureFlowed(session),
        AnalysisStage.Scanned => EnsureScanned(session),
        _ => EnsureEngine(session)
    };

    private (ProcedureInfo Info, Reko.Core.Program Program, Address Address) FindProcedure(Session session, Decompiler engine, Guid id)
    {
        ProcedureInfo info;
        lock (gate)
            info = session.Procedures.FirstOrDefault(procedure => procedure.Id == id)
                ?? throw new RequestException("UnknownProcedure", "The procedure ID does not belong to this session.");
        var program = FindProgram(session, engine, info.ProgramId);
        return (info, program, ParseAddress(program, info.Address));
    }

    private static void ApplyAssumptions(Session session, Decompiler engine)
    {
        foreach (var (id, values) in session.ProcedureAssumptions)
        {
            var info = session.Procedures.FirstOrDefault(procedure => procedure.Id == id);
            if (info is null)
                continue;
            var program = FindProgram(session, engine, info.ProgramId);
            program.EnsureUserProcedure(ParseAddress(program, info.Address), info.Name).Assume =
                values.Select(value => new RegisterValue_v2 { Register = value.Register, Value = value.Value }).ToList();
        }
    }

    public Task<RegisterValues> GetRegisterValuesAsync(RegisterValuesRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var (_, program, address) = FindProcedure(session, engine, request.ProcedureId);
        var values = program.User.Procedures.TryGetValue(address, out var user)
            ? user.Assume.Where(value => value.Register is not null)
                .Select(value => new RegisterValue(value.Register!, value.Value ?? "*")).ToArray()
            : [];
        var registers = program.Architecture.GetRegisters().Select(register => register.Name).Distinct()
            .Order(StringComparer.Ordinal).ToArray();
        lock (gate) return new RegisterValues(request.ProcedureId, values, registers, session.Info.Revision);
    });

    public Task<SessionInfo> SetRegisterValuesAsync(SetRegisterValuesRequest request) => OnEngine(() =>
    {
        if (request.Values is null || request.Values.Count > 64
            || request.Values.Select(value => value.Register).Distinct().Count() != request.Values.Count)
            throw new RequestException("InvalidRegisterValues", "Specify at most 64 distinct registers.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        foreach (var value in request.Values)
        {
            if (string.IsNullOrWhiteSpace(value.Register) || program.Architecture.GetRegister(value.Register) is null)
                throw new RequestException("InvalidRegisterValues", $"Unknown register for {program.Architecture.Name}: {value.Register}.");
            if (value.Value != "*")
            {
                try { Convert.ToUInt64(value.Value, 16); }
                catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
                {
                    throw new RequestException("InvalidRegisterValues", $"Use a hexadecimal value or * for {value.Register}.");
                }
            }
        }
        var user = program.EnsureUserProcedure(address, info.Name);
        var previous = user.Assume;
        var hadPrevious = session.ProcedureAssumptions.TryGetValue(info.Id, out var saved);
        lock (gate)
        {
            user.Assume = request.Values.Select(value => new RegisterValue_v2 { Register = value.Register, Value = value.Value }).ToList();
            if (request.Values.Count == 0) session.ProcedureAssumptions.Remove(info.Id);
            else session.ProcedureAssumptions[info.Id] = request.Values.ToArray();
            try { Commit(session, "RegisterValuesChanged"); }
            catch
            {
                user.Assume = previous;
                if (hadPrevious) session.ProcedureAssumptions[info.Id] = saved!;
                else session.ProcedureAssumptions.Remove(info.Id);
                throw;
            }
            return session.Info;
        }
    });

    private static ImageSegment FindSegment(Reko.Core.Program program, string address) =>
        program.SegmentMap.Segments.Values.FirstOrDefault(segment => segment.Address.ToString() == address)
            ?? throw new RequestException("InvalidAddress", "No segment starts at this address.");

    private static IEnumerable<ImageMapItem> TypedGlobals(Reko.Core.Program program, ImageSegment segment) =>
        program.ImageMap.Items.Values.Where(item => item is not ImageMapBlock && item.DataType is not UnknownType
            && segment.IsInRange(item.Address));

    private ProcedureInfo[] SegmentProcedures(Session session, Reko.Core.Program program, Guid programId, ImageSegment segment)
    {
        lock (gate)
            return session.Procedures.Where(procedure => procedure.ProgramId == programId
                && program.Architecture.TryParseAddress(procedure.Address, out var address) && segment.IsInRange(address))
                .ToArray();
    }

    public Task<SegmentInfo[]> GetSegmentsAsync(ProgramRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        // A restored session already has its procedure list. Merely drawing the
        // tree should not replay every analysis stage to count inferred globals.
        var stage = session.Info.AnalysisStage;
        var deferred = request.DeferAnalysis && (stage switch
        {
            AnalysisStage.Completed => !session.Analyzed,
            AnalysisStage.Analyzed => !session.Flowed,
            AnalysisStage.Scanned => !session.Scanned,
            _ => false
        });
        var engine = deferred ? EnsureEngine(session) : EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);

        // Parse addresses once. Count by linear range so overlapping segments
        // and real-mode aliases behave like ImageSegment.IsInRange.
        var procedures = new List<ulong>();
        foreach (var procedure in session.Procedures)
            if (procedure.ProgramId == request.ProgramId && program.Architecture.TryParseAddress(procedure.Address, out var address))
                procedures.Add(address.ToLinear());
        procedures.Sort();
        var globals = new List<ulong>();
        if (!deferred && stage != AnalysisStage.Initial)
        {
            foreach (var item in program.ImageMap.Items.Values)
                if (item is not ImageMapBlock && item.DataType is not UnknownType)
                    globals.Add(item.Address.ToLinear());
            globals.Sort();
        }
        return program.SegmentMap.Segments.Values.Select(segment => new SegmentInfo(
            new MemoryRegionInfo(segment.Name, segment.Address.ToString(), segment.ContentSize, segment.Access.ToString(),
                segment.MemoryArea is ByteMemoryArea ? 8 : program.Architecture.MemoryGranularity),
            CountInSegment(procedures, segment), CountInSegment(globals, segment), deferred)).ToArray();
    });

    private static int CountInSegment(List<ulong> addresses, ImageSegment segment)
    {
        int LowerBound(ulong value)
        {
            int low = 0, high = addresses.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (addresses[mid] < value) low = mid + 1;
                else high = mid;
            }
            return low;
        }
        var start = segment.Address.ToLinear();
        return LowerBound(start + segment.Size) - LowerBound(start);
    }

    public Task<ProcedurePage> GetSegmentProceduresAsync(SegmentProcedureRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var procedures = SegmentProcedures(session, program, request.ProgramId, FindSegment(program, request.SegmentAddress));
        if (request.Offset > procedures.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the procedure count.");
        var items = procedures.Skip(request.Offset).Take(request.Count).ToArray();
        var next = request.Offset + items.Length;
        lock (gate) return new ProcedurePage(items, procedures.Length, next < procedures.Length ? next : null, session.Info.Revision);
    });

    public Task<GlobalsPage> GetGlobalsAsync(GlobalsRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var globals = TypedGlobals(program, FindSegment(program, request.SegmentAddress)).ToArray();
        if (request.Offset > globals.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the global variable count.");
        var items = globals.Skip(request.Offset).Take(request.Count).Select(item =>
        {
            using var type = new StringWriter();
            new TypeReferenceFormatter(new TextFormatter(type)).WriteTypeReference(item.DataType);
            string value;
            using (var text = new StringWriter())
            {
                if (program.TryCreateImageReader(program.Architecture, item.Address, out var reader))
                {
                    try { item.DataType.Accept(new TypedDataDumper(reader, item.Size, new TextFormatter(text))); }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
                    {
                        text.Write($"<unreadable: {exception.Message}>");
                    }
                }
                value = text.ToString();
            }
            var name = program.ImageSymbols.TryGetValue(item.Address, out var symbol) && symbol.Name is { } symbolName
                ? symbolName : "";
            return new GlobalInfo(item.Address.ToString(), name, type.ToString(), (int) item.Size,
                value.Length > 512 ? value[..512] + "..." : value);
        }).ToArray();
        var next = request.Offset + items.Length;
        lock (gate) return new GlobalsPage(items, globals.Length, next < globals.Length ? next : null, session.Info.Revision);
    });

    public Task<SymbolList> LoadSymbolsAsync(SymbolsRequest request) => OnEngine(() =>
    {
        var path = AbsolutePath(request.Path);
        if (!File.Exists(path))
            throw new RequestException("InvalidPath", "The symbol file does not exist.");
        if (new FileInfo(path).Length > 256 * 1024 * 1024)
            throw new RequestException("FileTooLarge", "Symbol files larger than 256 MiB are not supported.");
        var session = FindSession(request.SessionId);
        FindProgram(session, EnsureEngine(session), request.ProgramId);
        var configuration = session.Services!.RequireService<IConfigurationService>();
        var bytes = File.ReadAllBytes(path);
        var unavailable = new List<string>();
        if (request.Provider is { Assembly: { } assembly } provider)
        {
            var plugin = SymbolClasses(assembly).SingleOrDefault(t => t.FullName == provider.Name)
                ?? throw new RequestException("NoSymbolSource", "Select an installed symbol source class.");
            return ReadSymbols(plugin, provider.Name)
                ?? throw new RequestException("NoSymbolSource", "This source cannot read the selected file.");
        }
        foreach (var definition in configuration.GetSymbolSources())
        {
            if (request.Provider is { } selected && definition.Name != selected.Name)
                continue;
            if (string.IsNullOrWhiteSpace(definition.TypeName))
                continue;
            Type type;
            try { type = runtime.GetType(definition.TypeName); }
            catch (Exception exception) when (exception is TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                unavailable.Add(definition.Name ?? definition.TypeName);
                continue;
            }
            if (ReadSymbols(type, definition.Name ?? type.Name) is { } result)
                return result;
        }
        throw new RequestException("NoSymbolSource", "No matching symbol source can read this file."
            + (unavailable.Count > 0 ? $" Configured but unavailable sources: {string.Join(", ", unavailable)}." : ""));

        SymbolList? ReadSymbols(Type type, string name)
        {
            using var source = (ISymbolSource) Activator.CreateInstance(type)!;
            if (!source.CanLoad(path, bytes))
                return null;
            var symbols = source.GetAllSymbols();
            return new SymbolList(path, name, symbols.Take(10000).Select(symbol =>
                new SymbolInfo(symbol.Address.ToString(), symbol.Name, symbol.Type.ToString())).ToArray(), symbols.Count);
        }
    });
}
