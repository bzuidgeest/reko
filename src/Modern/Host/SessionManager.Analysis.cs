using System.ComponentModel.Design;
using System.Security.Cryptography;
using System.Text;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Graphs;
using Reko.Core.Loading;
using Reko.Core.Hll.C;
using Reko.Core.Memory;
using Reko.Core.Services;
using Reko.Loading;
using Reko.Modern.Protocol;
using Reko.Services;
using Reko.Core.Serialization;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private ServiceContainer CreateServices(EngineListener listener, string? debugDirectory = null)
    {
        var services = new ServiceContainer();
        try
        {
            var fileSystem = new FileSystemService();
            services.AddService<IDecompilerService>(new DecompilerService());
            services.AddService<IPluginLoaderService>(new SessionPluginLoader(runtime));
            services.AddService<IFileSystemService>(fileSystem);
            services.AddService<IEventListener>(listener);
            services.AddService<IDecompilerEventListener>(listener);
            var configuration = RekoConfigurationService.Load(services, Path.Combine(runtime.DirectoryPath, "reko.config"));
            services.AddService<IConfigurationService>(configuration);
            services.AddService<ITypeLibraryLoaderService>(new TypeLibraryLoaderServiceImpl(services));
            var products = new ProductFiles();
            services.AddService<ProductFiles>(products);
            services.AddService<IDecompiledFileService>(new DecompiledFileService(services, products, listener));
            services.AddService<ITestGenerationService>(new TestGenerationService(services)
            {
                OutputDirectory = debugDirectory ?? outputDirectory
            });
            services.AddService<IOutputService>(new DiagnosticOutputService(listener));
            return services;
        }
        catch
        {
            services.Dispose();
            throw;
        }
    }

    private static string HashInput(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public Task<ProjectDetails> GetProjectDetailsAsync(SessionRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var engine = EnsureEngine(session);
        var programs = engine.Project.Programs.Select((program, index) =>
            new ProgramDetails(session.Info.Programs[index].Id, program.Name, program.Architecture.Name,
                program.Platform.Name, program.Location.FilesystemPath,
                program.Location.HasFragments ? program.Location.Fragments : null, program.AssemblerArchitecture,
                program.AssemblerArchitecture is null ? null : program.User.LoadAddress?.ToString())).ToArray();
        return new ProjectDetails(session.Info.Id, session.Info.InputPath, programs,
            engine.Project.MetadataFiles.Select(file => file.Location?.FilesystemPath)
                .OfType<string>().ToArray(),
            engine.Project.ScriptFiles.Select(file => file.Location.FilesystemPath).ToArray(),
            session.Info.Revision, session.Info.ProjectPath, session.Info.OutputDirectory);
    });

    private Decompiler EnsureEngine(Session session, IReadOnlyDictionary<string, byte[]>? overrides = null)
        => LoadEngine(session, overrides, out _)
            ?? throw new RequestException("UnsupportedInput", "Select an archive member to open.");

    private Decompiler? LoadEngine(Session session, IReadOnlyDictionary<string, byte[]>? overrides, out ArchiveItem[]? entries)
    {
        entries = null;
        if (session.Engine is { } existing)
            return existing;
        var comparer = PathComparer;
        var overlay = new Dictionary<string, byte[]>(overrides ?? new Dictionary<string, byte[]>(), comparer);
        string Hash(string path) => overlay.TryGetValue(path, out var bytes)
            ? Convert.ToHexString(SHA256.HashData(bytes)) : HashInput(path);
        string? expectedRootHash = null;
        if (!session.IsCandidate)
        {
            foreach (var (path, hash) in session.InputHashes)
            {
                if (comparer.Equals(path, session.Request.Path) && File.Exists(path))
                {
                    expectedRootHash = hash;
                    continue;
                }
                if (!File.Exists(path) || HashInput(path) != hash)
                    throw new RequestException("InputChanged", $"Referenced input is missing or has changed: {path}. Cached results remain available; reopen the input for new analysis.");
            }
        }
        var debugDirectory = Path.Combine(outputDirectory, session.Info.Id.ToString("N"), "debug");
        var services = CreateServices(session.Listener, debugDirectory);
        try
        {
            var rootBytes = File.ReadAllBytes(session.Request.Path);
            var rootHash = Convert.ToHexString(SHA256.HashData(rootBytes));
            if (expectedRootHash is not null && rootHash != expectedRootHash)
                throw new RequestException("InputChanged", $"Referenced input is missing or has changed: {session.Request.Path}. Cached results remain available; reopen the input for new analysis.");
            // Load the bytes we just verified. Keep the final on-disk check for
            // concurrent writes, even when the binary is also the root input.
            var loaderOverlay = new Dictionary<string, byte[]>(overlay, comparer);
            loaderOverlay.TryAdd(session.Request.Path, rootBytes);
            var isProjectFile = session.Request.Raw is null && session.Request.AssemblerArchitecture is null
                && TryReadProject(rootBytes, out _);
            if (isProjectFile && session.ProjectEdits.Length > 0)
                loaderOverlay[session.Request.Path] = EditProjectFile(rootBytes, session.Request.Path, session.ProjectEdits);
            var loader = new OverlayLoader(services, loaderOverlay);
            var location = ImageLocation.FromUri(session.Request.Path);
            foreach (var fragment in session.Request.Fragments ?? [])
                location = location.AppendFragment(fragment);
            var configuration = services.RequireService<IConfigurationService>();
            ILoadedImage input;
            if (session.Request.Raw is { } raw)
            {
                if (string.IsNullOrWhiteSpace(raw.Architecture) || string.IsNullOrWhiteSpace(raw.Platform)
                    || string.IsNullOrWhiteSpace(raw.LoadAddress) || string.IsNullOrWhiteSpace(raw.EntryPoint))
                    throw new RequestException("InvalidRawOptions", "Specify architecture, platform, load address and entry point.");
                var definition = configuration.GetArchitectures().FirstOrDefault(d => d.Name == raw.Architecture);
                var processor = DescribeProcessor(definition);
                var rawEdit = session.Info.Programs.FirstOrDefault() is { } firstProgram
                    ? session.ProgramPropertyEdits.GetValueOrDefault(firstProgram.Id) : null;
                var values = ValidateOptions(processor.Options, rawEdit?.ProcessorOptions ?? raw.ProcessorOptions);
                if (raw.Architecture == "pic" && values?.ContainsKey("Model") != true)
                    throw new RequestException("InvalidRawOptions", "Select a PIC model from the installed device database.");
                var processorOptions = values is { Count: > 0 } ? EngineOptions(values) : null;
                var architecture = configuration.GetArchitecture(raw.Architecture, processorOptions);
                if (processorOptions is not null) architecture?.LoadUserOptions(processorOptions);
                if (architecture is null || !architecture.TryParseAddress(raw.LoadAddress, out _)
                    || !architecture.TryParseAddress(raw.EntryPoint, out _)
                    || !configuration.GetEnvironments().Any(platform => platform.Name == raw.Platform))
                    throw new RequestException("InvalidRawOptions", "Unknown architecture/platform or an invalid architecture-specific address.");
                var rawProgram = loader.LoadRawImage(new LoadDetails
                {
                    Location = location,
                    ArchitectureName = raw.Architecture,
                    LoaderName = "raw",
                    ArchitectureOptions = processorOptions,
                    PlatformName = raw.Platform,
                    LoadAddress = raw.LoadAddress,
                    EntryPoint = new EntryPointDefinition { Address = raw.EntryPoint }
                });
                if (raw.PlatformOptions is { Count: > 0 } && rawEdit?.PlatformOptions is null)
                {
                    var settings = DescribePlatforms(configuration).GetValueOrDefault(raw.Platform) ?? [];
                    rawProgram.Platform.LoadUserOptions(EngineOptions(ValidateOptions(settings, raw.PlatformOptions)!));
                }
                input = rawProgram;
            }
            else if (session.Request.AssemblerArchitecture is { } assemblerArchitecture)
                input = Assemble(services, loader, location, assemblerArchitecture, session.Request.AssemblerLoadAddress);
            else
            {
                try { input = loader.Load(location); }
                catch (Exception exception) when (isProjectFile && exception is InvalidOperationException or ApplicationException or BadImageFormatException
                    or IOException or NotSupportedException or FormatException)
                {
                    throw new RequestException("LoadFailed", $"The project could not be loaded: {exception.Message}");
                }
            }
            if (input is IArchive archive)
            {
                entries = ReadArchive(archive);
                services.Dispose();
                return null;
            }
            if (isProjectFile && session.Request.ProjectPath is not null)
                throw new RequestException("InvalidRequest", "Open an existing project without a new project path.");
            var project = input switch
            {
                Reko.Core.Program program => Project.FromSingleProgram(program),
                Project loaded => loaded,
                _ => throw new RequestException("UnsupportedInput", "Use a recognized binary, a Reko project, or provide raw-image options.")
            };
            if (session.Listener.HasErrors)
                throw new RequestException("LoadFailed", "The loader reported errors. See host diagnostics.");
            if (!isProjectFile)
            {
                ApplyProjectEdits(project, loader, session.ProjectEdits);
                if (session.ProjectEdits.Any(edit => edit.Kind == ProjectInputKind.Script && edit.Add))
                    project.FireScriptEvent(Reko.Core.Scripts.ScriptEvent.OnProgramLoaded);
                if (session.Listener.HasErrors)
                    throw new RequestException("LoadFailed", "The loader reported errors while applying project inputs.");
            }
            if (project.Programs.Count == 0)
                throw new RequestException("InvalidProject", "A project must contain at least one program.");
            foreach (var edit in session.ProjectEdits.Where(edit => edit.Add && edit.Kind == ProjectInputKind.Binary))
            {
                var added = project.Programs.FirstOrDefault(program => comparer.Equals(program.Location.FilesystemPath, edit.Path))
                    ?? throw new RequestException("UnsupportedInput", "Add a recognized binary, not a project or archive.");
                var first = project.Programs[0];
                if (added.Architecture.Name != first.Architecture.Name || added.Platform.Name != first.Platform.Name)
                    throw new RequestException("IncompatibleProgram", "Added binaries must use the project's architecture and platform.");
            }
            if (session.Request.Raw is { } options
                && !project.Programs[0].SegmentMap.TryFindSegment(ParseAddress(project.Programs[0], options.EntryPoint), out _))
                throw new RequestException("InvalidRawOptions", "The entry point is outside the loaded image.");
            var programs = project.Programs.Select(program =>
                new ProgramInfo(Guid.NewGuid(), program.Name, program.Architecture.Name)).ToArray();
            if (session.RebuildProgramIds is { } ids)
            {
                programs = project.Programs.Select((program, index) =>
                    programs[index] with { Id = ids.GetValueOrDefault(program.Location.FilesystemPath, programs[index].Id) }).ToArray();
            }
            else if (session.Info.Programs.Count > 0)
            {
                if (!session.Info.Programs.Select(program => (program.Name, program.Architecture))
                    .SequenceEqual(programs.Select(program => (program.Name, program.Architecture))))
                    throw new RequestException("InputChanged", "The loaded project's program layout no longer matches its saved snapshot.");
                programs = session.Info.Programs.ToArray();
            }
            if (session.LibrarySettings is not null) project.Signatures = session.LibrarySettings;
            session.Listener.BindProject(project, programs);
            var hashes = new Dictionary<string, string>(comparer) { [session.Request.Path] = rootHash };
            foreach (var (program, index) in project.Programs.Select((program, index) => (program, index)))
            {
                if (session.ProgramPropertyEdits.TryGetValue(programs[index].Id, out var properties))
                    ApplyProgramProperties(services, loader, project, program, properties);
                var path = program.Location.FilesystemPath;
                if (!comparer.Equals(path, session.Request.Path) || overlay.ContainsKey(path))
                    hashes[path] = Hash(path);
                program.User.ExtractResources = session.AnalysisOptions.ExtractResources;
            }
            ReplayEdits(session, id => project.Programs[Array.FindIndex(programs, program => program.Id == id)], null, AnalysisStage.Initial);
            foreach (var dependency in project.MetadataFiles.Select(file => file.Location).OfType<ImageLocation>()
                .Concat(project.ScriptFiles.Select(file => file.Location)))
                hashes[dependency.FilesystemPath] = Hash(dependency.FilesystemPath);
            foreach (var (path, hash) in session.InputHashes)
            {
                if (hashes.TryGetValue(path, out var current) ? current != hash : !session.IsCandidate)
                    throw new RequestException("InputChanged", $"Referenced input changed while loading: {path}.");
            }
            if (HashInput(session.Request.Path) != rootHash)
                throw new RequestException("InputChanged", "The input changed while it was being loaded.");
            loaderOverlay.Clear();
            services.AddService<Loader>(loader);
            var engine = new Decompiler(project, services);
            services.RequireService<IDecompilerService>().Decompiler = engine;
            lock (gate)
            {
                session.Info = session.Info with
                {
                    Programs = programs,
                    IsAssembled = project.Programs.Any(program => program.AssemblerArchitecture is not null),
                    ProjectPath = session.Info.ProjectPath ?? (isProjectFile ? session.Request.Path : null)
                };
                ConfigureOutputs(session.Info, project, services);
                session.InputHashes = hashes;
                session.Services = services;
                session.Engine = engine;
                if (!session.IsCandidate && sessions.ContainsKey(session.Info.Id)) WatchScripts(session);
            }
            return engine;
        }
        catch
        {
            services.Dispose();
            throw;
        }
    }

    private static ILoadedImage Assemble(IServiceProvider services, Loader loader, ImageLocation location, string architectureName,
        string? loadAddress)
    {
        var configuration = services.RequireService<IConfigurationService>();
        var architecture = configuration.GetArchitectures().Any(item => item.Name == architectureName)
            ? configuration.GetArchitecture(architectureName) : null;
        if (architecture is null)
            throw new RequestException("UnknownArchitecture", $"Unknown architecture: {architectureName}.");
        // Segmented architectures default to the MS-DOS style base used by Reko's assembler tests.
        Address address;
        if (!string.IsNullOrWhiteSpace(loadAddress))
        {
            if (!architecture.TryParseAddress(loadAddress, out address))
                throw new RequestException("InvalidAddress", $"Use a valid {architectureName} load address.");
        }
        else if (!architecture.TryParseAddress("0C00:0000", out address) && !architecture.TryParseAddress("00100000", out address))
            throw new RequestException("InvalidAddress", $"Specify a load address for {architectureName}.");
        Reko.Core.Assemblers.IAssembler assembler;
        try { assembler = architecture.CreateAssembler(null); }
        catch (Exception exception) when (exception is NotSupportedException or NotImplementedException)
        {
            throw new RequestException("UnsupportedAssembler", $"The {architectureName} architecture has no assembler.");
        }
        try
        {
            return loader.AssembleExecutable(location, assembler, new DefaultPlatform(services, architecture), address);
        }
        catch (Exception exception) when (exception is not RequestException)
        {
            throw new RequestException("AssemblyFailed", $"Assembling {location.GetFilename()} failed: {exception.Message}");
        }
    }

    private static void ApplyProjectEdits(Project project, Loader loader, IReadOnlyList<ProjectInputEdit> edits)
    {
        var comparer = PathComparer;
        foreach (var edit in edits.Where(edit => !edit.Add))
        {
            if (edit.Kind != ProjectInputKind.Binary)
                throw new RequestException("InputChanged", $"Removed input is no longer in the project: {edit.Path}");
            var program = project.Programs.FirstOrDefault(item => comparer.Equals(item.Location.FilesystemPath, edit.Path))
                ?? throw new RequestException("InputChanged", $"Removed program is no longer in the project: {edit.Path}");
            project.Programs.Remove(program);
        }
        foreach (var edit in edits.Where(edit => edit.Add))
        {
            var location = ImageLocation.FromUri(edit.Path);
            switch (edit.Kind)
            {
            case ProjectInputKind.Binary:
                if (loader.Load(location) is not Reko.Core.Program added)
                    throw new RequestException("UnsupportedInput", "Add a recognized binary, not a project or archive.");
                added.EnvironmentMetadata = project.LoadedMetadata;
                project.AddProgram(location, added);
                break;
            case ProjectInputKind.Metadata:
                project.MetadataFiles.Add(new MetadataFile { Location = location });
                break;
            case ProjectInputKind.Script:
                var script = loader.LoadScript(location)
                    ?? throw new RequestException("UnsupportedInput", "No script loader recognizes this file.");
                project.ScriptFiles.Add(script);
                break;
            default: throw new RequestException("InvalidProjectInput", "Unknown project input kind.");
            }
        }
        if (edits.Any(edit => edit.Kind == ProjectInputKind.Metadata))
        {
            var platform = project.Programs.FirstOrDefault()?.Platform
                ?? throw new RequestException("InvalidProject", "A program is required to load metadata.");
            if (project.Programs.Any(program => program.Platform.Name != platform.Name))
                throw new RequestException("IncompatibleProgram", "Metadata editing requires a single project platform.");
            var library = platform.CreateMetadata();
            foreach (var metadata in project.MetadataFiles)
                library = loader.LoadMetadata(metadata.Location!, platform, library)
                    ?? throw new RequestException("UnsupportedInput", $"No metadata loader recognizes {metadata.Location}.");
            project.LoadedMetadata = library;
            foreach (var program in project.Programs) program.EnvironmentMetadata = library;
        }
    }

    private Decompiler EnsureAnalyzed(Session session)
    {
        RequireCompleted(session);
        var engine = EnsureEngine(session);
        if (session.Analyzed)
            return engine;
        ScanWithLibraries(session, engine);
        ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Scanned);
        engine.AnalyzeDataFlow();
        ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Analyzed);
        engine.ReconstructTypes();
        engine.StructureProgram();
        ApplyAssumptions(session, engine);
        ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Completed);
        if (session.Listener.HasErrors)
            throw new RequestException("AnalysisFailed", "Rebuilding the saved analysis failed. Cached results remain available.");
        foreach (var info in session.Procedures)
        {
            var program = FindProgram(session, engine, info.ProgramId);
            var address = ParseAddress(program, info.Address);
            if (!program.Procedures.TryGetValue(address, out var procedure))
                throw new RequestException("InputChanged", $"Saved procedure {info.Address} is no longer present.");
            procedure.Name = info.Name;
            // Cached automatic names are not user edits. Persisting them as user
            // procedures would prevent a later library scan from renaming them.
            if (session.ProcedureSignatures.TryGetValue(info.Id, out var signature))
                ApplySignature(program, procedure, program.EnsureUserProcedure(address, info.Name), signature);
        }
        session.Scanned = session.Flowed = session.Analyzed = true;
        return engine;
    }

    private Decompiler EnsureFlowed(Session session)
    {
        var engine = EnsureScanned(session);
        if (!session.Flowed)
        {
            engine.AnalyzeDataFlow();
            if (session.Listener.HasErrors)
                throw new RequestException("AnalysisFailed", "Rebuilding the saved data flow analysis failed. Cached results remain available.");
            ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Analyzed);
            session.Flowed = true;
        }
        return engine;
    }

    private Decompiler EnsureScanned(Session session)
    {
        RequireScanned(session);
        var engine = EnsureEngine(session);
        if (!session.Scanned)
        {
            engine.ExtractResources();
            ScanWithLibraries(session, engine);
            if (session.Listener.HasErrors)
                throw new RequestException("AnalysisFailed", "Rebuilding the saved scan failed. Cached results remain available.");
            ApplyAssumptions(session, engine);
            ReplayEdits(session, id => FindProgram(session, engine, id), engine, AnalysisStage.Scanned);
            session.Scanned = true;
        }
        return engine;
    }

    private static ProcedureInfo[] CaptureProcedures(Session session, Decompiler engine)
    {
        var previousProcedures = session.Procedures.ToDictionary(info => (info.ProgramId, info.Address));
        return engine.Project.Programs.SelectMany((program, index) =>
            program.Procedures.OrderBy(procedure => procedure.Key).Select(procedure =>
            {
                var programId = session.Info.Programs[index].Id;
                var address = procedure.Key.ToString();
                previousProcedures.TryGetValue((programId, address), out var previous);
                return new ProcedureInfo(previous?.Id ?? Guid.NewGuid(), programId, procedure.Value.Name, address,
                    previous?.Signature,
                    program.SegmentMap.TryFindSegment(procedure.Key, out var segment) ? segment.Name : null,
                    program.CallGraph.IsRootProcedure(procedure.Value), program.CallGraph.IsLeafProcedure(procedure.Value),
                    program.User.DebugTraceProcedures.Contains(procedure.Value.Name));
            })).ToArray();
    }

    private (ProcedureInfo[], Dictionary<Guid, (OutputInfo Info, string Text)>) CaptureProducts(Session session, Decompiler engine)
    {
        var procedures = CaptureProcedures(session, engine);
        var previousOutputs = session.Outputs.Values.ToDictionary(output => (output.Info.ProgramId, output.Info.Name));
        var outputs = new Dictionary<Guid, (OutputInfo, string)>();
        long totalBytes = 0;
        var written = session.Services!.RequireService<ProductFiles>().Written;
        foreach (var (program, index) in engine.Project.Programs.Select((program, index) => (program, index)))
        {
            foreach (var file in written.Where(f => PathComparer.Equals(Path.GetDirectoryName(f), program.SourceDirectory)).Order())
            {
                if (Path.GetExtension(file) is not (".c" or ".h" or ".asm" or ".dis"))
                    continue;
                var size = new FileInfo(file).Length;
                totalBytes += size;
                if (size > 16 * 1024 * 1024 || totalBytes > 64 * 1024 * 1024)
                    throw new RequestException("OutputTooLarge", "At most 16 MiB per output and 64 MiB per session are supported.");
                var text = File.ReadAllText(file);
                var name = Path.GetFileName(file);
                var programId = session.Info.Programs[index].Id;
                previousOutputs.TryGetValue((programId, name), out var previous);
                var id = previous.Info?.Id ?? Guid.NewGuid();
                outputs[id] = (new OutputInfo(id, name, text.Length, programId), text);
            }
        }
        if (!outputs.Values.Any(output => output.Item1.Name.EndsWith(".c", StringComparison.Ordinal)))
            throw new RequestException("NoOutput", "The engine produced no decompiled C output.");
        return (procedures, outputs);
    }

    private Task<T> OnEngine<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { completion.SetResult(operation()); }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Engine query/edit failed: {exception}");
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    private static Reko.Core.Program FindProgram(Session session, Decompiler engine, Guid id)
    {
        var index = session.Info.Programs.ToList().FindIndex(program => program.Id == id);
        return index >= 0 ? engine.Project.Programs[index]
            : throw new RequestException("UnknownProgram", "The program ID does not belong to this session.");
    }

    private static Address ParseAddress(Reko.Core.Program program, string value) =>
        !string.IsNullOrWhiteSpace(value) && program.Architecture.TryParseAddress(value, out var address)
            ? address : throw new RequestException("InvalidAddress", "Use a valid address for this program's architecture.");

    public Task<FormatCatalog> GetFormatsAsync() => OnEngine(() =>
    {
        using var services = CreateServices(new EngineListener());
        var configuration = services.RequireService<IConfigurationService>();
        return new FormatCatalog(configuration.GetArchitectures().Select(item => item.Name).OfType<string>().Order().ToArray(),
            configuration.GetEnvironments().Select(item => item.Name).OfType<string>().Order().ToArray(),
            configuration.GetArchitectures().Where(item => item.Name is not null)
                .Select(item => (item.Name, Settings: DescribeProcessor(item)))
                .Where(item => item.Settings.Options.Count > 0 || item.Settings.Models.Count > 0)
                .ToDictionary(item => item.Name!, item => item.Settings), DescribePlatforms(configuration));
    });

    public Task<MemoryRegionInfo[]> GetMemoryMapAsync(ProgramRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        return program.SegmentMap.Segments.Values.Select(segment => new MemoryRegionInfo(segment.Name,
            segment.Address.ToString(), segment.ContentSize, segment.Access.ToString(),
            segment.MemoryArea is ByteMemoryArea ? 8 : program.Architecture.MemoryGranularity)).ToArray();
    });

    public Task<MemoryChunk> ReadMemoryAsync(MemoryRequest request) => OnEngine(() =>
    {
        ValidateRange(0, request.Count, 4096);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        if (request.Offset < 0)
            throw new RequestException("InvalidRange", "The address offset must be nonnegative.");
        return ReadMemory(session, program, ParseAddress(program, request.Address) + request.Offset, request.Count);
    });

    private static (ByteMemoryArea Memory, ulong Offset, ulong SegmentOffset, ulong Remaining) StoredBytes(
        Reko.Core.Program program, Address address)
    {
        if (!program.SegmentMap.TryFindSegment(address, out var segment))
            throw new RequestException("InvalidAddress", "The address is not in a mapped memory region.");
        if (segment.MemoryArea is not ByteMemoryArea memory)
            throw new RequestException("UnsupportedMemory", "Byte views currently require a byte-addressable memory region.");
        var offset = address.ToLinear() - memory.BaseAddress.ToLinear();
        var segmentOffset = address.ToLinear() - segment.Address.ToLinear();
        if (offset >= (ulong) memory.Bytes.Length || segmentOffset >= segment.ContentSize)
            throw new RequestException("InvalidAddress", "No stored bytes exist at this address.");
        var remaining = Math.Min((ulong) memory.Bytes.Length - offset,
            (ulong) segment.ContentSize - segmentOffset);
        return (memory, offset, segmentOffset, remaining);
    }

    private static MemoryChunk ReadMemory(Session session, Reko.Core.Program program, Address address, int count)
    {
        var (memory, offset, segmentOffset, remaining) = StoredBytes(program, address);
        var length = (int) Math.Min((ulong) count, remaining);
        if (length == 0)
            throw new RequestException("InvalidAddress", "No stored bytes exist at this address.");
        var bytes = memory.Bytes.AsSpan(checked((int) offset), length).ToArray();
        var encoding = program.TextEncoding;
        var rows = Enumerable.Range(0, (length + 15) / 16).Select(index =>
        {
            var row = bytes.AsSpan(index * 16, Math.Min(16, length - index * 16)).ToArray();
            var rowAddress = address + index * 16;
            var text = new string(row.Select(value => encoding.GetString([value]) is [var c] && !char.IsControl(c) ? c : '.').ToArray());
            var kinds = new string(row.Select((_, i) => ItemKind(program, rowAddress + i)).ToArray());
            return new MemoryRow(rowAddress.ToString(), row, text, kinds,
                Enumerable.Range(0, row.Length).Select(i => (rowAddress + i).ToString()).ToArray());
        }).ToArray();
        var end = address + length;
        var labels = program.Procedures.Where(item => item.Key >= address && item.Key < end)
            .Select(item => new MemoryLabel(item.Key.ToString(), item.Value.Name)).ToArray();
        var previous = segmentOffset == 0 ? null : (address - (long) Math.Min((ulong) count, segmentOffset)).ToString();
        return new(address.ToString(), bytes,
            (ulong) length < remaining ? (address + length).ToString() : null, session.Info.Revision, rows, previous, labels);
    }

    public Task<DisassemblyPage> GetDisassemblyAsync(DisassemblyRequest request) => OnEngine(() =>
    {
        ValidateRange(0, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        var address = ParseAddress(program, request.Address);
        var architecture = request.Architecture is null ? program.Architecture
            : program.Architectures.TryGetValue(request.Architecture, out var alternate) ? alternate
            : throw new RequestException("UnknownArchitecture", $"The program has no {request.Architecture} architecture.");
        var bytes = ReadMemory(session, program, address, 4096);
        if (!program.TryCreateImageReader(architecture, address, bytes.Bytes.Length, out var reader))
            throw new RequestException("InvalidAddress", "Cannot create an instruction reader at this address.");
        var flags = (request.PcRelative ? Reko.Core.Machine.MachineInstructionRendererFlags.ResolvePcRelativeAddress : 0)
            | (request.Canonical ? Reko.Core.Machine.MachineInstructionRendererFlags.RenderInstructionsCanonically : 0);
        var options = new Reko.Core.Machine.MachineInstructionRendererOptions(flags: flags, platform: program.Platform);
        var instructions = architecture.CreateDisassembler(reader).Take(request.Count + 1).ToArray();
        var items = instructions.Take(request.Count).Select(instruction => RenderInstruction(program, instruction,
            ReadMemory(session, program, instruction.Address, instruction.Length).Bytes, options)).ToArray();
        var next = instructions.Length > request.Count ? instructions[request.Count].Address.ToString() : null;
        return new DisassemblyPage(items, next, session.Info.Revision);
    });

    public Task<ProcedureDetail> GetProcedureAsync(ProcedureDetailRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var info = session.Procedures.FirstOrDefault(procedure => procedure.Id == request.ProcedureId)
            ?? throw new RequestException("UnknownProcedure", "The procedure ID does not belong to this session.");
        var engine = EnsureAnalyzed(session);
        var program = FindProgram(session, engine, info.ProgramId);
        var procedure = program.Procedures[ParseAddress(program, info.Address)];
        using var text = new StringWriter();
        engine.WriteDecompiledObjects(program, info.Name + ".c", [procedure], text);
        if (text.GetStringBuilder().Length > 16 * 1024 * 1024)
            throw new RequestException("OutputTooLarge", "The procedure source exceeds 16 MiB.");
        return new ProcedureDetail(info, ReadText(text.ToString(), info.Id, request.Offset, request.Count, session.Info.Revision));
    });

    public Task<SessionInfo> RenameProcedureAsync(RenameProcedureRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128
            || !(char.IsAsciiLetter(request.Name[0]) || request.Name[0] == '_')
            || request.Name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_'))
            || CLexer.StdKeywords.ContainsKey(request.Name))
            throw new RequestException("InvalidName", "Use a C identifier of at most 128 ASCII characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var info = session.Procedures.FirstOrDefault(procedure => procedure.Id == request.ProcedureId)
            ?? throw new RequestException("UnknownProcedure", "The procedure ID does not belong to this session.");
        if (info.Name == request.Name)
            return session.Info;
        if (session.Procedures.Any(procedure => procedure.ProgramId == info.ProgramId && procedure.Id != info.Id && procedure.Name == request.Name))
            throw new RequestException("DuplicateName", "Another procedure in this program already has that name.");
        var engine = EnsureAnalyzed(session);
        var program = FindProgram(session, engine, info.ProgramId);
        var address = ParseAddress(program, info.Address);
        var procedure = program.Procedures[address];
        var oldName = procedure.Name;
        var user = program.EnsureUserProcedure(address, oldName);
        var oldUserName = user.Name;
        var oldProcedures = session.Procedures;
        var oldOutputs = session.Outputs;
        var rename = new StagedEdit(AnalysisStage.Completed, "rename", info.ProgramId, info.Address, info.Id, Text: request.Name);
        try
        {
            procedure.Name = request.Name;
            user.Name = request.Name;
            engine.WriteDecompilerProducts();
            if (session.Listener.HasErrors)
                throw new RequestException("AnalysisFailed", "Regenerating output after the edit failed.");
            var (procedures, outputs) = CaptureProducts(session, engine);
            lock (gate)
            {
                session.Procedures = procedures;
                session.Outputs = outputs;
                session.StagedEdits.Add(rename);
                Commit(session, "ProcedureRenamed");
                return session.Info;
            }
        }
        catch
        {
            procedure.Name = oldName;
            user.Name = oldUserName;
            lock (gate) { session.Procedures = oldProcedures; session.Outputs = oldOutputs; session.StagedEdits.Remove(rename); }
            throw;
        }
    });

    public Task<SessionInfo> EditProcedureSignatureAsync(EditProcedureSignatureRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Signature) || request.Signature.Length > 4096)
            throw new RequestException("InvalidSignature", "Provide a nonempty C function declaration of at most 4096 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var info = session.Procedures.FirstOrDefault(procedure => procedure.Id == request.ProcedureId)
            ?? throw new RequestException("UnknownProcedure", "The procedure ID does not belong to this session.");
        var engine = EnsureAnalyzed(session);
        var program = FindProgram(session, engine, info.ProgramId);
        var address = ParseAddress(program, info.Address);
        var procedure = program.Procedures[address];
        var user = program.EnsureUserProcedure(address, info.Name);
        var parsed = new UserSignatureBuilder(program).ParseFunctionDeclaration(request.Signature);
        if (parsed?.Signature is null)
            throw new RequestException("InvalidSignature", "The declaration could not be parsed as a C function signature.");
        var previousSignature = user.CSignature;
        var previousSerialized = user.Signature;
        var previousProcedureSignature = procedure.Signature;
        var previousProcedures = session.Procedures;
        var previousOutputs = session.Outputs;
        var hadSavedSignature = session.ProcedureSignatures.TryGetValue(info.Id, out var savedSignature);
        var signatureEdit = new StagedEdit(AnalysisStage.Completed, "signature", info.ProgramId, info.Address, info.Id, Text: request.Signature);
        try
        {
            ApplySignature(program, procedure, user, request.Signature);
            session.ProcedureSignatures[info.Id] = request.Signature;
            engine.WriteDecompilerProducts();
            if (session.Listener.HasErrors)
                throw new RequestException("AnalysisFailed", "Regenerating output after the signature edit failed.");
            var (procedures, outputs) = CaptureProducts(session, engine);
            for (var index = 0; index < procedures.Length; ++index)
                if (procedures[index].Id == info.Id)
                    procedures[index] = procedures[index] with { Signature = request.Signature };
            lock (gate)
            {
                session.Procedures = procedures;
                session.Outputs = outputs;
                session.StagedEdits.Add(signatureEdit);
                Commit(session, "ProcedureSignatureChanged");
                return session.Info;
            }
        }
        catch
        {
            user.CSignature = previousSignature;
            user.Signature = previousSerialized;
            procedure.Signature = previousProcedureSignature;
            if (hadSavedSignature)
                session.ProcedureSignatures[info.Id] = savedSignature!;
            else
                session.ProcedureSignatures.Remove(info.Id);
            lock (gate) { session.Procedures = previousProcedures; session.Outputs = previousOutputs; session.StagedEdits.Remove(signatureEdit); }
            throw;
        }
    });

    private static void ApplySignature(Reko.Core.Program program, Procedure procedure, UserProcedure user, string signature)
    {
        var parsed = new UserSignatureBuilder(program).ParseFunctionDeclaration(signature);
        if (parsed?.Signature is null)
            throw new RequestException("InvalidSignature", "A saved C function signature could not be parsed.");
        var serialized = parsed.Signature;
        procedure.Signature = program.CreateProcedureSerializer().Deserialize(serialized, procedure.Frame)
            ?? throw new RequestException("InvalidSignature", "The declaration did not produce a procedure signature.");
        user.CSignature = signature;
        user.Signature = serialized;
    }

    public Task<CallGraphPage> GetCallGraphAsync(CallGraphRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var byAddress = session.Procedures.Where(item => item.ProgramId == request.ProgramId)
            .ToDictionary(item => item.Address, item => item);
        var nodes = program.CallGraph.Procedures.Nodes
            .Select(procedure => byAddress.TryGetValue(procedure.EntryAddress.ToString(), out var info)
                ? new CallGraphNode(info.Id, info.Name, info.Address)
                : null)
            .Where(item => item is not null)
            .Cast<CallGraphNode>()
            .OrderBy(item => item.Address, StringComparer.Ordinal)
            .ToArray();
        var items = nodes.Skip(request.Offset).Take(request.Count).ToArray();
        var graphProcedures = program.CallGraph.Procedures.Nodes.ToDictionary(item => item.EntryAddress.ToString());
        var pageEdges = new HashSet<CallGraphEdge>();
        foreach (var item in items)
        {
            if (!graphProcedures.TryGetValue(item.Address, out var procedure))
                continue;
            foreach (var callee in program.CallGraph.Callees(procedure))
                if (byAddress.TryGetValue(callee.EntryAddress.ToString(), out var target))
                    pageEdges.Add(new(item.ProcedureId, target.Id));
            foreach (var caller in program.CallGraph.CallerProcedures(procedure))
                if (byAddress.TryGetValue(caller.EntryAddress.ToString(), out var source))
                    pageEdges.Add(new(source.Id, item.ProcedureId));
        }
        var next = request.Offset + items.Length;
        return new CallGraphPage(items, pageEdges.OrderBy(item => item.CallerId).ThenBy(item => item.CalleeId).ToArray(),
            nodes.Length, next < nodes.Length ? next : null, session.Info.Revision);
    });

    public Task<ResourcePage> ListResourcesAsync(ResourceListRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        var resources = FlattenResources(request.ProgramId, program.Resources).Select(item => item.Info).ToArray();
        if (request.Offset > resources.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the resource count.");
        var items = resources.Skip(request.Offset).Take(request.Count).ToArray();
        var next = request.Offset + items.Length;
        return new ResourcePage(items, resources.Length, next < resources.Length ? next : null, session.Info.Revision);
    });

    public Task<ResourceChunk> ReadResourceAsync(ResourceRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, WireProtocol.MaximumChunkLength);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        var resource = FlattenResources(request.ProgramId, program.Resources)
            .FirstOrDefault(item => item.Info.Id == request.ResourceId);
        if (resource.Info is null)
            throw new RequestException("UnknownResource", "The resource ID does not belong to this program.");
        var bytes = resource.Bytes ?? throw new RequestException("ResourceUnavailable", "The resource has no byte content.");
        if (request.Offset > bytes.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the resource length.");
        var length = Math.Min(request.Count, bytes.Length - request.Offset);
        var next = request.Offset + length;
        return new ResourceChunk(request.ResourceId, bytes.AsSpan(request.Offset, length).ToArray(),
            request.Offset, next < bytes.Length ? next : null, session.Info.Revision);
    });

    private static List<(ResourceInfo Info, byte[]? Bytes, ProgramResourceInstance Instance)> FlattenResources(
        Guid programId,
        IEnumerable<ProgramResource> resources)
    {
        var result = new List<(ResourceInfo, byte[]?, ProgramResourceInstance)>();
        void Visit(ProgramResource resource, string path)
        {
            var itemPath = string.IsNullOrEmpty(path) ? resource.Name ?? "(unnamed)" : $"{path}/{resource.Name ?? "(unnamed)"}";
            if (resource is ProgramResourceGroup group)
            {
                foreach (var child in group.Resources)
                    Visit(child, itemPath);
                return;
            }
            if (resource is not ProgramResourceInstance instance)
                return;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{programId:N}:{itemPath}:{instance.Type}:{instance.FileExtension}"));
            var id = new Guid(digest.AsSpan(0, 16));
            result.Add((new ResourceInfo(id, programId, instance.Name ?? "(unnamed)", itemPath,
                instance.Type, instance.FileExtension, instance.Bytes?.Length ?? 0), instance.Bytes, instance));
        }
        foreach (var resource in resources)
            Visit(resource, "");
        return result;
    }
}
