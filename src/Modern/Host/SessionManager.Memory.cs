using System.Text;
using Reko.Core;
using Reko.Core.Collections;
using Reko.Core.Expressions;
using Reko.Core.Hll.C;
using Reko.Core.Machine;
using Reko.Core.Memory;
using Reko.Core.Output;
using Reko.Core.Serialization;
using Reko.Core.Types;
using Reko.Core.Visualizers;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private static readonly (VisualizerInfo Info, Visualizer Visualizer)[] Visualizers =
    [
        (new("ascii", "ASCII strings", 64, 2), new AsciiStringVisualizer()),
        (new("codedata", "Code and data", 64, 2), new CodeDataVisualizer()),
        (new("heatmap", "Heat map", 64, 2), new HeatmapVisualizer()),
    ];

    private static char ItemKind(Reko.Core.Program program, Address address) =>
        !program.ImageMap.TryFindItem(address, out var item) ? 'u'
        : item is ImageMapBlock ? 'c'
        : item.DataType is UnknownType ? 'u' : 'd';

    private static void RequireIdle(Session session)
    {
        if (session.Job is { State: JobState.Queued or JobState.Running })
            throw new RequestException("AnalysisRunning", "Wait for the running analysis to finish before editing.");
    }

    private static Address ParseMappedAddress(Reko.Core.Program program, string value)
    {
        var address = ParseAddress(program, value);
        if (!program.SegmentMap.TryFindSegment(address, out _))
            throw new RequestException("InvalidAddress", "The address is not in a mapped memory region.");
        return address;
    }

    private static string FormatType(DataType type)
    {
        using var text = new StringWriter();
        new TypeReferenceFormatter(new TextFormatter(text)).WriteTypeReference(type);
        return text.ToString();
    }

    private void ReplayEdits(Session session, Func<Guid, Reko.Core.Program> program, Decompiler? engine, AnalysisStage stage)
    {
        foreach (var edit in session.StagedEdits.Where(edit => edit.Stage == stage))
            ApplyEdit(session, program(edit.ProgramId), engine, edit);
    }

    private static Address ProcedureAddress(Session session, Reko.Core.Program program, Guid? id)
    {
        var info = session.Procedures.FirstOrDefault(procedure => procedure.Id == id)
            ?? throw new RequestException("InputChanged", "An edited procedure is no longer present.");
        return ParseAddress(program, info.Address);
    }

    private static void ApplyEdit(Session session, Reko.Core.Program program, Decompiler? engine, StagedEdit edit)
    {
        switch (edit.Kind)
        {
        case "procedure":
            ApplyProcedureEdit(program, ProcedureAddress(session, program, edit.ProcedureId), edit.Procedure!);
            break;
        case "debugTrace":
            var traced = ProcedureAddress(session, program, edit.ProcedureId);
            var name = program.Procedures.TryGetValue(traced, out var procedure) ? procedure.Name
                : session.Procedures.First(item => item.Id == edit.ProcedureId).Name;
            if (edit.Flag) program.User.DebugTraceProcedures.Add(name);
            else program.User.DebugTraceProcedures.Remove(name);
            break;
        case "markType":
            MarkType(program, ParseAddress(program, edit.Address!), edit.EndAddress is { } end ? ParseAddress(program, end) : null, edit.Text!);
            break;
        case "markProcedure":
            var address = ParseAddress(program, edit.Address!);
            if (edit.Stage == AnalysisStage.Initial || engine is null)
                program.EnsureUserProcedure(address, program.NamingPolicy.ProcedureName(address));
            else
            {
                var architecture = program.Architectures.TryGetValue(edit.Text ?? program.Architecture.Name, out var found)
                    ? found : throw new RequestException("UnknownArchitecture", $"Unknown architecture: {edit.Text}.");
                var scanned = engine.ScanProcedure(new ProgramAddress(program, address), architecture);
                program.EnsureUserProcedure(address, scanned.Name);
            }
            break;
        case "registers":
            var at = ParseAddress(program, edit.Address!);
            if (edit.Values is not { Length: > 0 } values)
                program.User.RegisterValues.Remove(at);
            else
                program.User.RegisterValues[at] = values.Select(value =>
                {
                    var register = program.Architecture.GetRegister(value.Register)
                        ?? throw new RequestException("InvalidRegisterValues", $"Unknown register: {value.Register}.");
                    return new UserRegisterValue(register, value.Value == "*"
                        ? InvalidConstant.Create(register.DataType)
                        : Constant.Create(register.DataType, Convert.ToUInt64(value.Value, 16)));
                }).ToList();
            break;
        case "callSite":
            var call = ParseAddress(program, edit.Address!);
            program.User.Calls[call] = new UserCallData { Address = call, NoReturn = edit.Flag };
            break;
        case "textEncoding":
            program.User.TextEncoding = edit.Text is null ? null : Encoding.GetEncoding(edit.Text);
            break;
        default:
            throw new InvalidDataException($"Unknown saved edit: {edit.Kind}.");
        }
    }

    private static void ApplyProcedureEdit(Reko.Core.Program program, Address address, ProcedureUserEdit edit)
    {
        var user = program.EnsureUserProcedure(address, edit.Name);
        user.Name = edit.Name;
        program.Procedures.TryGetValue(address, out var procedure);
        if (procedure is not null) procedure.Name = edit.Name;
        if (edit.Signature is { } signature)
        {
            var parsed = new UserSignatureBuilder(program).ParseFunctionDeclaration(signature);
            if (parsed?.Signature is null)
                throw new RequestException("InvalidSignature", "The declaration could not be parsed as a C function signature.");
            user.CSignature = signature;
            user.Signature = parsed.Signature;
            if (procedure is not null)
                procedure.Signature = program.CreateProcedureSerializer().Deserialize(parsed.Signature, procedure.Frame)
                    ?? throw new RequestException("InvalidSignature", "The declaration did not produce a procedure signature.");
        }
        else
        {
            user.CSignature = null;
            user.Signature = null;
        }
        user.Decompile = edit.Decompile;
        user.Characteristics = new ProcedureCharacteristics
        {
            Allocator = edit.Allocator,
            Terminates = edit.Terminates,
            IsAlloca = edit.IsAlloca,
            VarargsParserClass = string.IsNullOrWhiteSpace(edit.VarargsParser) ? null : edit.VarargsParser
        };
    }

    private static ImageMapItem MarkType(Reko.Core.Program program, Address address, Address? end, string type)
    {
        var dataType = HungarianParser.Parse(type)
            ?? throw new RequestException("InvalidType", "Use a Hungarian-notation type such as i32, pch or ab.");
        if (dataType is ArrayType array && array.ElementType.Size != 0 && end is { } last && last >= address)
            array.Length = (int) (((last - address) + 1) / array.ElementType.Size);
        return program.AddUserGlobalItem(program.Architecture, address, dataType);
    }

    // Applies an edit to the live engine and records it; on failure the engine is rebuilt from persisted state.
    private SessionInfo CommitStagedEdit(Session session, StagedEdit edit, string kind, Action apply)
    {
        lock (gate)
        {
            var procedures = session.Procedures;
            var outputs = session.Outputs;
            var signatures = new Dictionary<Guid, string>(session.ProcedureSignatures);
            try
            {
                apply();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", "The engine reported errors while applying the edit.");
                session.StagedEdits.Add(edit);
                Commit(session, kind);
                return session.Info;
            }
            catch
            {
                session.StagedEdits.Remove(edit);
                session.Procedures = procedures;
                session.Outputs = outputs;
                session.ProcedureSignatures = signatures;
                if (session.Job is { } job) job.FrozenSnapshot ??= Snapshot(job);
                session.Services?.Dispose();
                session.Services = null;
                session.Engine = null;
                session.Scanned = false;
                session.Analyzed = false;
                session.Listener = new EngineListener();
                throw;
            }
        }
    }

    private static void ValidateIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128
            || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
            || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_'))
            || CLexer.StdKeywords.ContainsKey(name))
            throw new RequestException("InvalidName", "Use a C identifier of at most 128 ASCII characters.");
    }

    public Task<SignatureCheck> CheckSignatureAsync(SignatureCheckRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Signature) || request.Signature.Length > 4096)
            return new SignatureCheck(false, null, "Provide a C function declaration of at most 4096 characters.");
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        try
        {
            var parsed = new UserSignatureBuilder(program).ParseFunctionDeclaration(request.Signature);
            return parsed?.Signature is null
                ? new SignatureCheck(false, null, "The declaration is not a C function signature.")
                : new SignatureCheck(true, parsed.Name, null);
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ApplicationException
            or NotSupportedException or NotImplementedException or KeyNotFoundException or IndexOutOfRangeException)
        {
            return new SignatureCheck(false, null, exception.Message);
        }
    });

    public Task<ProcedureUser> GetProcedureUserAsync(ProcedureUserRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        program.User.Procedures.TryGetValue(address, out var user);
        var characteristics = user?.Characteristics
            ?? (program.Procedures.TryGetValue(address, out var procedure) ? procedure.Characteristics : null);
        lock (gate)
            return new ProcedureUser(info.Id, info.Name, user?.CSignature, user?.Decompile ?? true,
                characteristics?.Allocator ?? false, characteristics?.Terminates ?? false, characteristics?.IsAlloca ?? false,
                characteristics?.VarargsParserClass, program.User.DebugTraceProcedures.Contains(info.Name), session.Info.Revision);
    });

    public Task<SessionInfo> EditProcedureAsync(EditProcedureRequest request) => OnEngine(() =>
    {
        if (request.VarargsParser?.Length > 256 || request.Signature?.Length > 4096)
            throw new RequestException("InvalidProcedure", "The signature or varargs parser name is too long.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        RequireIdle(session);
        var stage = session.Info.AnalysisStage;
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        var signature = string.IsNullOrWhiteSpace(request.Signature) ? null : request.Signature.Trim();
        var name = request.Name;
        if (signature is not null)
        {
            var parsed = new UserSignatureBuilder(program).ParseFunctionDeclaration(signature);
            if (parsed?.Signature is null)
                throw new RequestException("InvalidSignature", "The declaration could not be parsed as a C function signature.");
            name = parsed.Name ?? name;
        }
        ValidateIdentifier(name);
        lock (gate)
            if (session.Procedures.Any(procedure => procedure.ProgramId == info.ProgramId && procedure.Id != info.Id && procedure.Name == name))
                throw new RequestException("DuplicateName", "Another procedure in this program already has that name.");
        var edit = new StagedEdit(stage, "procedure", info.ProgramId, info.Address, info.Id, Procedure: new(name, signature,
            request.Decompile, request.Allocator, request.Terminates, request.IsAlloca, request.VarargsParser));
        return CommitStagedEdit(session, edit, "ProcedureEdited", () =>
        {
            ApplyProcedureEdit(program, address, edit.Procedure!);
            if (signature is null) session.ProcedureSignatures.Remove(info.Id);
            else session.ProcedureSignatures[info.Id] = signature;
            ProcedureInfo[] procedures;
            if (stage == AnalysisStage.Completed)
            {
                engine.WriteDecompilerProducts();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", "Regenerating output after the edit failed.");
                (procedures, var outputs) = CaptureProducts(session, engine);
                session.Outputs = outputs;
            }
            else
                procedures = CaptureProcedures(session, engine);
            session.Procedures = procedures.Select(procedure => procedure.Id == info.Id
                ? procedure with { Signature = signature } : procedure).ToArray();
        });
    });

    public Task<SessionInfo> SetDebugTraceAsync(DebugTraceRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, _) = FindProcedure(session, engine, request.ProcedureId);
        var edit = new StagedEdit(session.Info.AnalysisStage, "debugTrace", info.ProgramId, info.Address, info.Id, Flag: request.Enabled);
        return CommitStagedEdit(session, edit, "ProcedureDebugTraceChanged", () =>
        {
            ApplyEdit(session, program, engine, edit);
            session.Procedures = session.Procedures.Select(procedure => procedure.Id == info.Id
                ? procedure with { DebugTrace = request.Enabled } : procedure).ToArray();
        });
    });

    public Task<SessionInfo> MarkProcedureAsync(MarkProcedureRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var stage = session.Info.AnalysisStage;
        if (stage == AnalysisStage.Completed)
            throw new RequestException("AnalysisCompleted", "Mark procedures before finishing decompilation; restarting analysis is not available.");
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        if (request.Architecture is { } architecture && !program.Architectures.ContainsKey(architecture))
            throw new RequestException("UnknownArchitecture", $"The program has no {architecture} architecture.");
        if (program.Procedures.ContainsKey(address))
            throw new RequestException("DuplicateProcedure", "A procedure already starts at this address.");
        var edit = new StagedEdit(stage, "markProcedure", request.ProgramId, address.ToString(), Text: request.Architecture);
        return CommitStagedEdit(session, edit, "ProcedureMarked", () =>
        {
            ApplyEdit(session, program, engine, edit);
            if (stage == AnalysisStage.Scanned)
                session.Procedures = CaptureProcedures(session, engine);
        });
    });

    public Task<MarkedItem> MarkTypeAsync(MarkTypeRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Type) || request.Type.Length > 256)
            throw new RequestException("InvalidType", "Use a Hungarian-notation type of at most 256 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        var end = request.EndAddress is { Length: > 0 } text ? ParseMappedAddress(program, text) : (Address?) null;
        var parsed = HungarianParser.Parse(request.Type)
            ?? throw new RequestException("InvalidType", "Use a Hungarian-notation type such as i32, pch or ab.");
        try { parsed.Accept(new Reko.Core.Serialization.DataTypeSerializer()); }
        catch (NotImplementedException)
        {
            throw new RequestException("InvalidType", "The type has an unknown part and cannot be stored in the project.");
        }
        var edit = new StagedEdit(session.Info.AnalysisStage, "markType", request.ProgramId, address.ToString(),
            Text: request.Type, EndAddress: end?.ToString());
        ImageMapItem? item = null;
        var info = CommitStagedEdit(session, edit, "TypeMarked", () => item = MarkType(program, address, end, request.Type));
        return new MarkedItem(item!.Address.ToString(), (int) item.Size, FormatType(item.DataType),
            (item.Address + item.Size).ToString(), info.Revision);
    });

    public Task<InstructionRegisterValues> GetInstructionRegisterValuesAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        var values = program.User.RegisterValues.TryGetValue(address, out var list)
            ? list.Select(value => new RegisterValue(value.Register.Name,
                value.Value.IsValid ? value.Value.ToUInt64().ToString("X") : "*")).ToArray()
            : [];
        var registers = program.Architecture.GetRegisters().Select(register => register.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        lock (gate) return new InstructionRegisterValues(address.ToString(), values, registers, session.Info.Revision);
    });

    public Task<SessionInfo> SetInstructionRegisterValuesAsync(SetInstructionRegisterValuesRequest request) => OnEngine(() =>
    {
        if (request.Values is null || request.Values.Count > 64
            || request.Values.Select(value => value.Register).Distinct().Count() != request.Values.Count)
            throw new RequestException("InvalidRegisterValues", "Specify at most 64 distinct registers.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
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
        var edit = new StagedEdit(session.Info.AnalysisStage, "registers", request.ProgramId, address.ToString(), Values: request.Values.ToArray());
        return CommitStagedEdit(session, edit, "RegisterValuesChanged", () => ApplyEdit(session, program, engine, edit));
    });

    private static bool IsCall(Reko.Core.Program program, Address address) =>
        program.CreateDisassembler(program.Architecture, address).FirstOrDefault() is { } instruction
        && instruction.InstructionClass.HasFlag(InstrClass.Call);

    public Task<CallSiteInfo> GetCallSiteAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        lock (gate)
            return new CallSiteInfo(address.ToString(), IsCall(program, address),
                program.User.Calls.TryGetValue(address, out var call) && call.NoReturn, session.Info.Revision);
    });

    public Task<SessionInfo> SetCallSiteAsync(SetCallSiteRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        if (!IsCall(program, address))
            throw new RequestException("NotACall", "Call-site properties apply only to call instructions.");
        var edit = new StagedEdit(session.Info.AnalysisStage, "callSite", request.ProgramId, address.ToString(), Flag: request.NoReturn);
        return CommitStagedEdit(session, edit, "CallSiteChanged", () => ApplyEdit(session, program, engine, edit));
    });

    public static TextEncodingInfo[] GetTextEncodings() =>
        Encoding.GetEncodings().OrderBy(item => item.DisplayName, StringComparer.CurrentCulture)
            .Select(item => new TextEncodingInfo(item.Name, item.DisplayName)).ToArray();

    public Task<SessionInfo> SetTextEncodingAsync(SetTextEncodingRequest request) => OnEngine(() =>
    {
        if (request.Encoding is { } name)
        {
            try { Encoding.GetEncoding(name); }
            catch (ArgumentException)
            {
                throw new RequestException("UnknownEncoding", $"Unknown text encoding: {name}.");
            }
        }
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var edit = new StagedEdit(session.Info.AnalysisStage, "textEncoding", request.ProgramId, Text: request.Encoding);
        return CommitStagedEdit(session, edit, "TextEncodingChanged", () => ApplyEdit(session, program, engine, edit));
    });

    public Task<DumpText> DumpMemoryAsync(RangeRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var start = ParseMappedAddress(program, request.Start);
        var end = ParseMappedAddress(program, request.End);
        if (end < start || end - start >= 65536)
            throw new RequestException("InvalidRange", "Copy at most 64 KiB, with the end at or after the start.");
        using var text = new StringWriter();
        new Dumper(program).DumpData(program.SegmentMap, program.Architecture, new AddressRange(start, end), new TextFormatter(text));
        return new DumpText(text.ToString());
    });

    public Task<string> ReadPointerAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        if (!program.TryCreateImageReader(program.Architecture, address, out var reader)
            || !reader.TryRead(program.Platform.PointerType, out var value))
            throw new RequestException("InvalidAddress", "No pointer can be read at this address.");
        return program.Architecture.MakeAddressFromConstant(value, false).ToString();
    });

    public Task<ImageMapView> GetImageMapAsync(ImageMapRequest request) => OnEngine(() =>
    {
        if (request.BytesPerCell < 1 || request.MaxCells < 1 || request.MaxCells > 65536)
            throw new RequestException("InvalidRange", "Use at least one byte per cell and at most 65536 cells.");
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var segments = program.SegmentMap.Segments.Values.ToArray();
        var cells = segments.Sum(segment => (segment.Size + request.BytesPerCell - 1) / request.BytesPerCell);
        if (cells > request.MaxCells)
            throw new RequestException("ZoomTooFine", $"The image needs {cells} cells at this zoom; use more bytes per cell.");
        var result = segments.Select(segment =>
        {
            var count = (int) ((segment.Size + request.BytesPerCell - 1) / request.BytesPerCell);
            var text = new char[count];
            for (var i = 0; i < count; ++i)
                text[i] = ItemKind(program, segment.Address + i * request.BytesPerCell);
            return new ImageMapSegment(segment.Name, segment.Address.ToString(), segment.Size, new string(text));
        }).ToArray();
        int? markSegment = null;
        long? markCell = null;
        if (request.Mark is { } mark)
        {
            var marked = ParseAddress(program, mark);
            var index = Array.FindIndex(segments, segment => segment.IsInRange(marked));
            if (index >= 0)
            {
                markSegment = index;
                markCell = (marked - segments[index].Address) / request.BytesPerCell;
            }
        }
        lock (gate) return new ImageMapView(result, request.BytesPerCell, session.Info.Revision, markSegment, markCell);
    });

    public static VisualizerInfo[] GetVisualizers() => Visualizers.Select(item => item.Info).ToArray();

    public Task<Visualization> VisualizeAsync(VisualizeRequest request) => OnEngine(() =>
    {
        if (request.Length < 1 || request.Length > 65536)
            throw new RequestException("InvalidRange", "Visualize between 1 and 65536 bytes.");
        var visualizer = Visualizers.FirstOrDefault(item => item.Info.Id == request.Visualizer).Visualizer
            ?? throw new RequestException("UnknownVisualizer", $"Unknown visualizer: {request.Visualizer}.");
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = ParseAddress(program, request.Address);
        if (!program.SegmentMap.TryFindSegment(address, out var segment) || segment.MemoryArea is not ByteMemoryArea memory)
            throw new RequestException("UnsupportedMemory", "Visualizers require a byte-addressable memory region.");
        var remaining = Math.Min(segment.EndAddress - address, memory.BaseAddress + memory.Bytes.Length - address);
        var length = (int) Math.Min(request.Length, remaining);
        if (length <= 0)
            throw new RequestException("InvalidAddress", "No stored bytes exist at this address.");
        var colors = visualizer.RenderBuffer(program, memory, address, length, null);
        var annotations = visualizer.RenderAnnotations(program, address, length, null)
            .Select(item => new VisualAnnotationInfo(item.Address.ToString(), item.Text, item.Address - address)).ToArray();
        return new Visualization(address.ToString(), colors, annotations, length < remaining ? (address + length).ToString() : null);
    });

    private sealed class PartsRenderer(Reko.Core.Program program) : MachineInstructionRenderer
    {
        private readonly StringBuilder text = new();
        public List<InstructionPart> Parts { get; } = [];
        public Address Address { get; private set; }
        private void Flush()
        {
            if (text.Length == 0) return;
            Parts.Add(new(text.ToString(), "text"));
            text.Clear();
        }
        public void Finish() => Flush();
        public void BeginInstruction(Address addr) => Address = addr;
        public void EndInstruction() { }
        public void BeginOperand() { }
        public void EndOperand() { }
        public void AddAnnotation(string? annotation) { }
        public void WriteMnemonic(string mnemonic)
        {
            Flush();
            Parts.Add(new(mnemonic, "mnemonic"));
        }
        public void WriteAddress(string formattedAddress, Address address)
        {
            Flush();
            if (program.Procedures.TryGetValue(address, out var procedure))
                Parts.Add(new(procedure.Name, "procedure", address.ToString()));
            else if (program.ImageSymbols.TryGetValue(address, out var symbol) && symbol.Name is { } name)
                Parts.Add(new(name, "address", address.ToString()));
            else
                Parts.Add(new(formattedAddress, "address", address.ToString()));
        }
        public void WriteAddress(string formattedAddress, ulong address) => WriteAddress(formattedAddress, Address.Ptr64(address));
        public void Tab() => text.Append(' ');
        public void WriteChar(char c) => text.Append(c);
        public void WriteString(string? s) => text.Append(s);
        public void WriteUInt32(uint u) => text.Append(u);
        public void WriteFormat(string fmt, params object[] parms) => text.AppendFormat(fmt, parms);
    }

    private static InstructionInfo RenderInstruction(Reko.Core.Program program, MachineInstruction instruction, byte[] bytes,
        MachineInstructionRendererOptions options)
    {
        var renderer = new PartsRenderer(program);
        instruction.Render(renderer, options);
        renderer.Finish();
        return new InstructionInfo(instruction.Address.ToString(), bytes, string.Concat(renderer.Parts.Select(part => part.Text)),
            renderer.Parts, program.Procedures.TryGetValue(instruction.Address, out var procedure) ? procedure.Name : null,
            instruction.InstructionClass.HasFlag(InstrClass.Call));
    }

    // Forms' Find selected pattern search, with hit addresses computed per segment.
    private static SearchPage SearchPattern(Session session, Reko.Core.Program program, SearchRequest request)
    {
        Reko.Core.Dfa.Automaton? automaton;
        try { automaton = Reko.Core.Dfa.Automaton.CreateFromPattern(request.Query); }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new RequestException("InvalidQuery", $"Invalid byte pattern: {exception.Message}");
        }
        if (automaton is null)
            throw new RequestException("InvalidQuery", "Invalid byte pattern; use hexadecimal bytes, ? wildcards, *, + and alternatives.");
        var hits = new List<SearchHit>();
        long scanned = 0;
        foreach (var segment in program.SegmentMap.Segments.Values)
        {
            if (segment.MemoryArea is not ByteMemoryArea memory || segment.ContentSize == 0) continue;
            var start = (int) (segment.Address - memory.BaseAddress);
            var end = (int) Math.Min(memory.Bytes.Length, start + (long) segment.ContentSize);
            if (start < 0 || start >= end) continue;
            scanned += end - start;
            if (scanned > 64 * 1024 * 1024)
                throw new RequestException("SearchLimitExceeded", "Search is limited to 64 MiB of mapped bytes per request.");
            foreach (var offset in automaton.GetMatches(memory.Bytes, start, end))
            {
                var address = memory.BaseAddress + offset;
                hits.Add(new(address.ToString(), Convert.ToHexString(memory.Bytes.AsSpan(offset, Math.Min(16, end - offset)))));
                if (hits.Count > 10000)
                    throw new RequestException("SearchLimitExceeded", "Search matched more than 10000 locations.");
            }
        }
        var items = hits.Skip(request.Offset).Take(request.Count).ToArray();
        var next = request.Offset + items.Length;
        return new SearchPage(items, hits.Count, next < hits.Count ? next : null, session.Info.Revision);
    }
}
