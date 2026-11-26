using System.ComponentModel.Design;
using System.Security.Cryptography;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Loading;
using Reko.Core.Hll.C;
using Reko.Core.Memory;
using Reko.Core.Services;
using Reko.Loading;
using Reko.Modern.Protocol;
using Reko.Services;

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
            services.AddService<IDecompiledFileService>(new DecompiledFileService(services, fileSystem, listener));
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

    private Decompiler EnsureEngine(Session session)
    {
        if (session.Engine is { } existing)
            return existing;
        foreach (var (path, hash) in session.InputHashes)
        {
            if (!File.Exists(path) || HashInput(path) != hash)
                throw new RequestException("InputChanged", $"Referenced input is missing or has changed: {path}. Cached results remain available; reopen the input for new analysis.");
        }
        var debugDirectory = Path.Combine(outputDirectory, session.Info.Id.ToString("N"), "debug");
        Directory.CreateDirectory(debugDirectory);
        var services = CreateServices(session.Listener, debugDirectory);
        try
        {
            var loader = new Loader(services);
            var rootHash = HashInput(session.Request.Path);
            var location = ImageLocation.FromUri(session.Request.Path);
            ILoadedImage input;
            if (session.Request.Raw is { } raw)
            {
                if (string.IsNullOrWhiteSpace(raw.Architecture) || string.IsNullOrWhiteSpace(raw.Platform)
                    || string.IsNullOrWhiteSpace(raw.LoadAddress) || string.IsNullOrWhiteSpace(raw.EntryPoint))
                    throw new RequestException("InvalidRawOptions", "Specify architecture, platform, load address and entry point.");
                var configuration = services.RequireService<IConfigurationService>();
                var architecture = configuration.GetArchitecture(raw.Architecture);
                if (architecture is null || !architecture.TryParseAddress(raw.LoadAddress, out _)
                    || !architecture.TryParseAddress(raw.EntryPoint, out _)
                    || !configuration.GetEnvironments().Any(platform => platform.Name == raw.Platform))
                    throw new RequestException("InvalidRawOptions", "Unknown architecture/platform or an invalid architecture-specific address.");
                input = loader.LoadRawImage(new LoadDetails
                {
                    Location = location,
                    ArchitectureName = raw.Architecture,
                    PlatformName = raw.Platform,
                    LoadAddress = raw.LoadAddress,
                    EntryPoint = new EntryPointDefinition { Address = raw.EntryPoint }
                });
            }
            else
            {
                input = loader.Load(location);
            }
            var project = input switch
            {
                Reko.Core.Program program => Project.FromSingleProgram(program),
                Project loaded => loaded,
                _ => throw new RequestException("UnsupportedInput", "Use a recognized binary, a Reko project, or provide raw-image options.")
            };
            if (project.Programs.Count == 0 || session.Listener.HasErrors)
                throw new RequestException("LoadFailed", "The project has no programs or the loader reported errors. See host diagnostics.");
            if (session.Request.Raw is { } options
                && !project.Programs[0].SegmentMap.TryFindSegment(ParseAddress(project.Programs[0], options.EntryPoint), out _))
                throw new RequestException("InvalidRawOptions", "The entry point is outside the loaded image.");
            var programs = project.Programs.Select(program =>
                new ProgramInfo(Guid.NewGuid(), program.Name, program.Architecture.Name)).ToArray();
            if (session.Info.Programs.Count > 0)
            {
                if (!session.Info.Programs.Select(program => (program.Name, program.Architecture))
                    .SequenceEqual(programs.Select(program => (program.Name, program.Architecture))))
                    throw new RequestException("InputChanged", "The loaded project's program layout no longer matches its saved snapshot.");
                programs = session.Info.Programs.ToArray();
            }
            var hashes = new Dictionary<string, string> { [session.Request.Path] = rootHash };
            foreach (var (program, index) in project.Programs.Select((program, index) => (program, index)))
            {
                var path = program.Location.FilesystemPath;
                hashes[path] = HashInput(path);
                var directory = Path.Combine(outputDirectory, session.Info.Id.ToString("N"), programs[index].Id.ToString("N"));
                Directory.CreateDirectory(directory);
                program.SourceDirectory = directory;
                program.IncludeDirectory = directory;
                program.DisassemblyDirectory = directory;
                program.ResourcesDirectory = Path.Combine(directory, "resources");
                program.User.ExtractResources = false;
            }
            foreach (var dependency in project.MetadataFiles.Select(file => file.Location).OfType<ImageLocation>()
                .Concat(project.ScriptFiles.Select(file => file.Location)))
                hashes[dependency.FilesystemPath] = HashInput(dependency.FilesystemPath);
            if (HashInput(session.Request.Path) != rootHash)
                throw new RequestException("InputChanged", "The input changed while it was being loaded.");
            var engine = new Decompiler(project, services);
            services.RequireService<IDecompilerService>().Decompiler = engine;
            lock (gate)
            {
                session.Info = session.Info with { Programs = programs };
                session.InputHashes = hashes;
                session.Services = services;
                session.Engine = engine;
            }
            return engine;
        }
        catch
        {
            services.Dispose();
            throw;
        }
    }

    private Decompiler EnsureAnalyzed(Session session)
    {
        RequireCompleted(session);
        var engine = EnsureEngine(session);
        if (session.Analyzed)
            return engine;
        engine.ScanPrograms();
        engine.AnalyzeDataFlow();
        engine.ReconstructTypes();
        engine.StructureProgram();
        if (session.Listener.HasErrors)
            throw new RequestException("AnalysisFailed", "Rebuilding the saved analysis failed. Cached results remain available.");
        foreach (var info in session.Procedures)
        {
            var program = FindProgram(session, engine, info.ProgramId);
            var address = ParseAddress(program, info.Address);
            if (!program.Procedures.TryGetValue(address, out var procedure))
                throw new RequestException("InputChanged", $"Saved procedure {info.Address} is no longer present.");
            procedure.Name = info.Name;
            program.EnsureUserProcedure(address, info.Name).Name = info.Name;
        }
        session.Analyzed = true;
        return engine;
    }

    private (ProcedureInfo[], Dictionary<Guid, (OutputInfo Info, string Text)>) CaptureProducts(Session session, Decompiler engine)
    {
        var previousProcedures = session.Procedures.ToDictionary(info => (info.ProgramId, info.Address));
        var previousOutputs = session.Outputs.Values.ToDictionary(output => (output.Info.ProgramId, output.Info.Name));
        var procedures = engine.Project.Programs.SelectMany((program, index) =>
            program.Procedures.OrderBy(procedure => procedure.Key).Select(procedure =>
            {
                var programId = session.Info.Programs[index].Id;
                var address = procedure.Key.ToString();
                previousProcedures.TryGetValue((programId, address), out var previous);
                return new ProcedureInfo(previous?.Id ?? Guid.NewGuid(), programId, procedure.Value.Name, address);
            })).ToArray();
        var outputs = new Dictionary<Guid, (OutputInfo, string)>();
        long totalBytes = 0;
        foreach (var (program, index) in engine.Project.Programs.Select((program, index) => (program, index)))
        {
            foreach (var file in Directory.EnumerateFiles(program.SourceDirectory).Order())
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
            configuration.GetEnvironments().Select(item => item.Name).OfType<string>().Order().ToArray());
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
        return ReadMemory(session, program, ParseAddress(program, request.Address), request.Count);
    });

    private static MemoryChunk ReadMemory(Session session, Reko.Core.Program program, Address address, int count)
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
        var length = (int) Math.Min((ulong) count, remaining);
        if (length == 0)
            throw new RequestException("InvalidAddress", "No stored bytes exist at this address.");
        return new(address.ToString(), memory.Bytes.AsSpan(checked((int) offset), length).ToArray(),
            (ulong) length < remaining ? (address + length).ToString() : null, session.Info.Revision);
    }

    public Task<DisassemblyPage> GetDisassemblyAsync(DisassemblyRequest request) => OnEngine(() =>
    {
        ValidateRange(0, request.Count, 200);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        var address = ParseAddress(program, request.Address);
        var bytes = ReadMemory(session, program, address, 4096);
        if (!program.TryCreateImageReader(program.Architecture, address, bytes.Bytes.Length, out var reader))
            throw new RequestException("InvalidAddress", "Cannot create an instruction reader at this address.");
        var instructions = program.Architecture.CreateDisassembler(reader).Take(request.Count + 1).ToArray();
        var items = instructions.Take(request.Count).Select(instruction => new InstructionInfo(instruction.Address.ToString(),
            ReadMemory(session, program, instruction.Address, instruction.Length).Bytes, instruction.ToString())).ToArray();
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
                Commit(session, "ProcedureRenamed");
                return session.Info;
            }
        }
        catch
        {
            procedure.Name = oldName;
            user.Name = oldUserName;
            lock (gate) { session.Procedures = oldProcedures; session.Outputs = oldOutputs; }
            throw;
        }
    });
}
