using Reko.Core;
using Reko.Core.Graphs;
using Reko.Core.Loading;
using Reko.Core.Collections;
using Reko.Core.Machine;
using Reko.Core.Memory;
using Reko.Core.Output;
using Reko.Core.Types;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

// Analysis restart and the decompiled-code documents of the Windows Forms code view, shared by every frontend.
public sealed partial class SessionManager
{
    private const int MaximumCodeLines = 200_000;
    private const int MaximumGraphBlocks = 1000;

    // Forms resets the programs and keeps their user data; the host keeps every edit by replaying it from the start.
    public Task<SessionInfo> RestartAsync(RevisionRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        lock (gate)
        {
            if (session.Info.AnalysisStage == AnalysisStage.Initial && session.Job is null)
                return session.Info;
            var previous = (session.Info, session.Job, session.StagedEdits, session.ProcedureAssumptions, session.ProcedureSignatures,
                session.Outputs, session.Engine, session.Services, session.Listener, session.Scanned, session.Flowed, session.Analyzed);
            var promoted = session.StagedEdits.Select(edit => edit with { Stage = AnalysisStage.Initial }).ToList();
            foreach (var (id, values) in session.ProcedureAssumptions)
                if (session.Procedures.FirstOrDefault(procedure => procedure.Id == id) is { } info)
                    promoted.Add(new StagedEdit(AnalysisStage.Initial, "assume", info.ProgramId, info.Address, id, Text: info.Name, Values: values));
            session.StagedEdits = promoted;
            session.ProcedureAssumptions = [];
            session.ProcedureSignatures = [];
            session.Outputs = [];
            var oldScan = session.LibraryScan;
            session.LibraryScan = null;
            session.Job = null;
            session.Info = session.Info with { JobId = null, AnalysisStage = AnalysisStage.Initial };
            session.Engine = null;
            session.CodeLayouts.Clear();
            session.Services = null;
            session.Listener = new EngineListener();
            session.Scanned = session.Flowed = session.Analyzed = false;
            try
            {
                EnsureEngine(session);
                Commit(session, "AnalysisRestarted");
            }
            catch
            {
                session.LibraryScan = oldScan;
                session.Services?.Dispose();
                (session.Info, session.Job, session.StagedEdits, session.ProcedureAssumptions, session.ProcedureSignatures,
                    session.Outputs, session.Engine, session.Services, session.Listener, session.Scanned, session.Flowed, session.Analyzed) = previous;
                throw;
            }
            previous.Services?.Dispose();
            return session.Info;
        }
    });

    private static void ApplyCodeEdit(Session session, Reko.Core.Program program, Decompiler? engine, StagedEdit edit)
    {
        switch (edit.Kind)
        {
        case "rename":
        {
            var address = ProcedureAddress(session, program, edit);
            program.EnsureUserProcedure(address, edit.Text!).Name = edit.Text!;
            if (program.Procedures.TryGetValue(address, out var procedure)) procedure.Name = edit.Text!;
            break;
        }
        case "signature":
        {
            var address = ProcedureAddress(session, program, edit);
            var name = program.Procedures.TryGetValue(address, out var procedure) ? procedure.Name : program.NamingPolicy.ProcedureName(address);
            var user = program.EnsureUserProcedure(address, name);
            if (procedure is not null)
                ApplySignature(program, procedure, user, edit.Text!);
            else
            {
                user.CSignature = edit.Text;
                user.Signature = new Reko.Core.Hll.C.UserSignatureBuilder(program).ParseFunctionDeclaration(edit.Text!)?.Signature;
            }
            break;
        }
        case "assume":
            program.EnsureUserProcedure(ProcedureAddress(session, program, edit), edit.Text!).Assume =
                edit.Values!.Select(value => new Reko.Core.Serialization.RegisterValue_v2 { Register = value.Register, Value = value.Value }).ToList();
            break;
        case "declaration":
            ApplyDeclaration(program, engine, edit.Stage, ParseAddress(program, edit.Address!), edit.Text!);
            break;
        case "markString":
            ApplyMarkString(program, edit);
            break;
        case "comment":
            UserDeclarations.SetComment(program, ParseAddress(program, edit.Address!), edit.Text);
            break;
        case "label":
        {
            var block = edit.Stage == AnalysisStage.Initial ? null
                : program.Procedures.TryGetValue(ProcedureAddress(session, program, edit), out var procedure)
                    ? procedure.ControlGraph.Blocks.FirstOrDefault(item => item.Id == edit.Block) : null;
            if (block is not null)
                UserDeclarations.SetBlockLabel(program, block, edit.Text);
            else if (string.IsNullOrWhiteSpace(edit.Text))
                program.User.BlockLabels.Remove(edit.Block!);
            else
                program.User.BlockLabels[edit.Block!] = edit.Text.Trim();
            break;
        }
        default:
            throw new InvalidDataException($"Unknown saved edit: {edit.Kind}.");
        }
    }

    private static ParsedDeclaration ApplyDeclaration(Reko.Core.Program program, Decompiler? engine, AnalysisStage stage, Address address, string text)
    {
        var declaration = UserDeclarations.Parse(program, address, text);
        if (declaration.Kind == DeclarationKind.Invalid)
            throw new RequestException("InvalidDeclaration", "Enter a C function or global variable declaration, or a procedure name.");
        var needsScan = UserDeclarations.Apply(program, address, declaration);
        if (declaration.Kind == DeclarationKind.Signature && program.Procedures.TryGetValue(address, out var procedure))
            ApplySignature(program, procedure, program.User.Procedures[address], declaration.Text);
        if (needsScan && stage == AnalysisStage.Scanned && engine is not null)
            engine.ScanProcedure(new ProgramAddress(program, address), program.Architecture);
        return declaration;
    }

    private Dictionary<(Guid, string), Guid> ProcedureIds(Session session)
    {
        lock (gate) return session.Procedures.ToDictionary(procedure => (procedure.ProgramId, procedure.Address), procedure => procedure.Id);
    }

    private static CodeLine[] ToCodeLines(Reko.Core.Program program, Guid programId, IReadOnlyDictionary<(Guid, string), Guid> procedures,
        IEnumerable<StyledTextLine> lines)
    {
        CodeSpan Span(StyledTextSpan span)
        {
            var style = span.Style switch
            {
                StyledTextFormatter.CommentStyle => "comment",
                StyledTextFormatter.KeywordStyle => "keyword",
                StyledTextFormatter.TypeStyle => "type",
                StyledTextFormatter.LabelStyle => "label",
                StyledTextFormatter.LinkStyle => "link",
                _ => null
            };
            switch (span.Tag)
            {
            case Procedure procedure:
                var entry = procedure.EntryAddress.ToString();
                return new(span.Text, style, entry, "procedure",
                    procedures.TryGetValue((programId, entry), out var id) ? id : null);
            case Address address:
                return new(span.Text, style, address.ToString(), "address");
            case ulong linear when MapLinear(program, linear) is { } mapped:
                return new(span.Text, style, mapped.ToString(), "address");
            case Block block:
                return new(span.Text, style, block.Id, "block");
            default:
                return new(span.Text, style);
            }
        }
        return lines.Select(line => new CodeLine(line.Spans.Select(Span).ToArray(),
            line.Tag is Address address ? address.ToString() : null)).ToArray();
    }

    private static Address? MapLinear(Reko.Core.Program program, ulong linear)
    {
        try
        {
            var address = program.SegmentMap.MapLinearAddressToAddress(linear);
            return program.SegmentMap.TryFindSegment(address, out _) ? address : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static CodeText Page(CodeLine[] lines, int offset, int count, long revision)
    {
        if (offset > lines.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the line count.");
        var items = lines.Skip(offset).Take(count).ToArray();
        var next = offset + items.Length;
        return new CodeText(items, offset, lines.Length, next < lines.Length ? next : null, revision);
    }

    private static StyledTextFormatter CodeFormatter() => new() { UseTabs = false };

    // The Forms ProcedureCodeModel: IR blocks before structuring and C-like code afterwards.
    public Task<ProcedureCode> GetProcedureCodeAsync(CodeRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 5000);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        if (!program.Procedures.TryGetValue(address, out var procedure))
            throw new RequestException("UnknownProcedure", "The procedure is no longer in the program.");
        var formatter = CodeFormatter();
        new AbsynCodeFormatter(formatter).Write(procedure);
        var styled = formatter.GetStyledLines();
        if (styled.Count > MaximumCodeLines)
            throw new RequestException("OutputTooLarge", $"The procedure exceeds {MaximumCodeLines} lines.");
        var lines = ToCodeLines(program, info.ProgramId, ProcedureIds(session), styled);
        lock (gate) return new ProcedureCode(info, Page(lines, request.Offset, request.Count, session.Info.Revision), session.Info.AnalysisStage);
    });

    // The globals of a segment as the Forms code view renders them with GlobalDataWriter.
    public Task<CodeText> GetGlobalsCodeAsync(GlobalsCodeRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 5000);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var segment = FindSegment(program, request.SegmentAddress);
        var formatter = CodeFormatter();
        var writer = new GlobalDataWriter(program, formatter, false, false,
            session.Services ?? throw new InvalidOperationException("The session engine has no services."));
        foreach (var item in TypedGlobals(program, segment))
        {
            formatter.Begin(item.Address);
            writer.WriteGlobalVariable(item.Address, item.DataType, item.Name ?? "<unnamed>");
            formatter.WriteLine("");
            if (formatter.GetStyledLines().Count > MaximumCodeLines)
                throw new RequestException("OutputTooLarge", $"The globals exceed {MaximumCodeLines} lines.");
        }
        var lines = ToCodeLines(program, request.ProgramId, ProcedureIds(session), formatter.GetStyledLines());
        lock (gate) return Page(lines, request.Offset, request.Count, session.Info.Revision);
    });

    // The Forms MixedCodeDataModel: comments, procedure labels, disassembled code blocks and memory dumps of data.
    public Task<ListingPage> GetListingAsync(ListingRequest request) => OnEngine(() =>
    {
        ValidateRange(0, request.Count, 1000);
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var start = ParseMappedAddress(program, request.Address);
        var procedures = ProcedureIds(session);
        var lines = new List<CodeLine>();
        Address? address = start;
        var annotated = new HashSet<Address>();
        while (address is { } current && lines.Count < request.Count)
        {
            if (!program.SegmentMap.TryFindSegment(current, out var segment) || segment.MemoryArea is not { } memory
                || !memory.IsValidAddress(current) || current >= segment.EndAddress)
            {
                address = program.SegmentMap.Segments.Keys.Where(key => key > current).Cast<Address?>().FirstOrDefault();
                continue;
            }
            if (annotated.Add(current))
            {
                if (UserDeclarations.GetComment(program, current) is { } comment)
                    foreach (var text in comment.Split('\n'))
                        lines.Add(new([new("; " + text.TrimEnd('\r'), "comment")], current.ToString(), "comment"));
                if (program.Procedures.TryGetValue(current, out var entry))
                    lines.Add(ProcedureLabel(program, request.ProgramId, procedures, entry, current));
            }
            program.ImageMap.TryFindItem(current, out var item);
            address = item is ImageMapBlock { Block.Procedure: { } owner }
                ? ListCode(program, owner.Architecture, current, lines)
                : ListData(program, memory, item, current, segment, lines);
        }
        var previous = PreviousListingAddress(program, start, request.Count);
        var anchor = UserDeclarations.Anchor(program, start);
        var procedureId = program.Procedures.ContainsKey(anchor)
            && procedures.TryGetValue((request.ProgramId, anchor.ToString()), out var id) ? id : (Guid?) null;
        lock (gate) return new ListingPage(start.ToString(), lines, address?.ToString(), previous?.ToString(), session.Info.Revision, procedureId);
    });

    private static CodeLine ProcedureLabel(Reko.Core.Program program, Guid programId, IReadOnlyDictionary<(Guid, string), Guid> procedures,
        Procedure procedure, Address address) =>
        new([new(procedure.Name, "label", address.ToString(), "procedure",
            procedures.TryGetValue((programId, address.ToString()), out var id) ? id : null), new(":")], address.ToString(), "label");

    private static Address? ListCode(Reko.Core.Program program, IProcessorArchitecture architecture, Address address, List<CodeLine> lines)
    {
        var instruction = program.CreateDisassembler(architecture, address).FirstOrDefault();
        if (instruction is null || instruction.Length <= 0)
            return address + 1;
        var options = new MachineInstructionRendererOptions(flags: MachineInstructionRendererFlags.ResolvePcRelativeAddress, platform: program.Platform);
        var bytes = program.SegmentMap.TryFindSegment(address, out var segment) && segment.MemoryArea is ByteMemoryArea memory
            ? memory.Bytes.AsSpan((int) (address - memory.BaseAddress), (int) Math.Min(instruction.Length, memory.Bytes.Length - (address - memory.BaseAddress))).ToArray()
            : [];
        var rendered = RenderInstruction(program, instruction, bytes, options);
        var spans = new List<CodeSpan>
        {
            new(rendered.Address, "address", rendered.Address, "address"),
            new(" " + Convert.ToHexString(bytes).PadRight(16) + " ", "bytes")
        };
        spans.AddRange((rendered.Parts ?? []).Select(part => part.Kind switch
        {
            "mnemonic" => new CodeSpan(part.Text, "mnemonic"),
            "procedure" => new CodeSpan(part.Text, "link", part.Target, "procedure"),
            "address" => new CodeSpan(part.Text, "link", part.Target, "address"),
            _ => new CodeSpan(part.Text)
        }));
        lines.Add(new(spans, rendered.Address, "code"));
        return address + instruction.Length;
    }

    private static Address? ListData(Reko.Core.Program program, MemoryArea memory, ImageMapItem? item, Address address, ImageSegment segment,
        List<CodeLine> lines)
    {
        var end = item is not null && item.Size > 0 && item.EndAddress <= segment.EndAddress ? item.EndAddress : segment.EndAddress;
        var kind = item is null || item.DataType is UnknownType ? "unknown" : "data";
        if (!program.TryCreateImageReader(program.Architecture, address, end - address, out var reader))
            return end;
        var output = new ListingOutput();
        memory.Formatter.RenderLine(reader, program.TextEncoding, output);
        lines.Add(new(output.Spans.ToArray(), address.ToString(), kind));
        return reader.Address > address ? reader.Address : end;
    }

    private static Address? PreviousListingAddress(Reko.Core.Program program, Address start, int count)
    {
        if (!program.SegmentMap.TryFindSegment(start, out var segment))
            return null;
        if (start == segment.Address)
            return program.SegmentMap.Segments.Keys.Where(key => key < start).Cast<Address?>().LastOrDefault();
        var previous = start - 1;
        if (!program.ImageMap.TryFindItem(previous, out var item) || item is ImageMapBlock)
            return item?.Address ?? segment.Address;
        var back = Math.Min(start - item.Address, 16L * count);
        var candidate = start - back;
        return candidate < segment.Address ? segment.Address : candidate;
    }

    private sealed class ListingOutput : IMemoryFormatterOutput
    {
        private readonly System.Text.StringBuilder text = new();
        public List<CodeSpan> Spans { get; } = [];
        public void BeginLine() { text.Clear(); text.Append(' '); }
        public void RenderAddress(Address addr) => Spans.Add(new(addr.ToString(), "address", addr.ToString(), "address"));
        public void RenderUnit(Address addr, string sUnit) => Spans.Add(new(" " + sUnit, "data"));
        public void RenderFillerSpan(int nChunks, int nCellsPerChunk) => Spans.Add(new(new string(' ', (1 + nCellsPerChunk) * nChunks)));
        public void RenderUnitAsText(Address addr, string sUnit) => text.Append(sUnit);
        public void RenderTextFillerSpan(int padding) => text.Append(' ', padding);
        public void EndLine(Reko.Core.Expressions.Constant[] units) => Spans.Add(new(text.ToString(), "comment"));
    }

    // The Forms CfgGraphGenerator nodes and edges; frontends lay out and draw the graph.
    public Task<FlowGraph> GetFlowGraphAsync(CodeRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        if (!program.Procedures.TryGetValue(address, out var procedure))
            throw new RequestException("UnknownProcedure", "The procedure is no longer in the program.");
        var graph = ProcedureFlowGraph.Create(procedure);
        var blocks = graph.Blocks.Take(MaximumGraphBlocks).ToArray();
        var included = blocks.ToHashSet();
        var procedures = ProcedureIds(session);
        var nodes = blocks.Select(block =>
        {
            var formatter = CodeFormatter();
            var code = new AbsynCodeFormatter(formatter);
            new ProcedureFormatter(procedure, code).WriteBlock(block, code);
            return new FlowGraphNode(block.Id, block.DisplayName, block.Address.ToString(),
                ToCodeLines(program, info.ProgramId, procedures, formatter.GetStyledLines().Take(200)));
        }).ToArray();
        var edges = graph.Edges.Where(edge => included.Contains(edge.From) && included.Contains(edge.To))
            .Select(edge => new FlowGraphEdge(edge.From.Id, edge.To.Id)).ToArray();
        lock (gate) return new FlowGraph(info.Id, nodes, edges, graph.Blocks.Count > blocks.Length, session.Info.Revision);
    });

    public Task<DeclarationInfo> GetDeclarationAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = UserDeclarations.Anchor(program, ParseMappedAddress(program, request.Address));
        lock (gate)
            return new DeclarationInfo(address.ToString(), UserDeclarations.GetDeclaration(program, address),
                UserDeclarations.IsProcedure(program, address), UserDeclarations.Hint(program, address), session.Info.Revision);
    });

    public Task<DeclarationCheck> CheckDeclarationAsync(DeclarationRequest request) => OnEngine(() =>
    {
        if (request.Text is null || request.Text.Length > 4096)
            return new DeclarationCheck(false, nameof(DeclarationKind.Invalid), null, "Enter at most 4096 characters.");
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var declaration = UserDeclarations.Parse(program, ParseMappedAddress(program, request.Address), request.Text);
        return new DeclarationCheck(declaration.Kind != DeclarationKind.Invalid, declaration.Kind.ToString(), declaration.Name,
            declaration.Kind == DeclarationKind.Invalid ? "Not a C function or global variable declaration, nor a procedure name." : null);
    });

    // The Forms DeclarationFormInteractor: names and signatures of procedures, or global variable declarations.
    public Task<SessionInfo> SetDeclarationAsync(SetDeclarationRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 4096)
            throw new RequestException("InvalidDeclaration", "Provide a declaration of at most 4096 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var stage = session.Info.AnalysisStage;
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        var parsed = UserDeclarations.Parse(program, address, request.Text);
        if (parsed.Kind == DeclarationKind.Invalid)
            throw new RequestException("InvalidDeclaration", "Enter a C function or global variable declaration, or a procedure name.");
        var isProcedure = program.Procedures.ContainsKey(address);
        ProcedureInfo? info;
        lock (gate) info = session.Procedures.FirstOrDefault(procedure => procedure.ProgramId == request.ProgramId && procedure.Address == address.ToString());
        if (parsed.Kind is DeclarationKind.Signature or DeclarationKind.Name)
        {
            ValidateIdentifier(parsed.Name ?? "");
            lock (gate)
                if (session.Procedures.Any(procedure => procedure.ProgramId == request.ProgramId && procedure.Id != info?.Id && procedure.Name == parsed.Name))
                    throw new RequestException("DuplicateName", "Another procedure in this program already has that name.");
            if (!isProcedure && stage >= AnalysisStage.Analyzed)
                throw new RequestException("AnalysisCompleted", "Declare new procedures before data flow analysis, or restart the analysis first.");
        }
        var edit = new StagedEdit(stage, "declaration", request.ProgramId, address.ToString(), info?.Id, Text: parsed.Text);
        return CommitStagedEdit(session, edit, "DeclarationChanged", () =>
        {
            ApplyDeclaration(program, engine, stage, address, parsed.Text);
            if (info is not null && parsed.Kind == DeclarationKind.Signature)
                session.ProcedureSignatures[info.Id] = parsed.Text;
            if (stage < AnalysisStage.Scanned)
                return;
            ProcedureInfo[] procedures;
            if (stage == AnalysisStage.Completed && parsed.Kind != DeclarationKind.Global)
            {
                engine.WriteDecompilerProducts();
                if (session.Listener.HasErrors)
                    throw new RequestException("AnalysisFailed", "Regenerating output after the declaration failed.");
                (procedures, var outputs) = CaptureProducts(session, engine);
                session.Outputs = outputs;
            }
            else
                procedures = CaptureProcedures(session, engine);
            session.Procedures = procedures.Select(procedure => info is not null && procedure.Id == info.Id && parsed.Kind == DeclarationKind.Signature
                ? procedure with { Signature = parsed.Text } : procedure).ToArray();
        });
    });

    public Task<CommentInfo> GetCommentAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        lock (gate) return new CommentInfo(address.ToString(), UserDeclarations.GetComment(program, address), session.Info.Revision);
    });

    // The Forms CommentFormInteractor. The scanner injects comments into code, so decompiled code shows them after a restart.
    public Task<SessionInfo> SetCommentAsync(SetCommentRequest request) => OnEngine(() =>
    {
        if (request.Text?.Length > 4096)
            throw new RequestException("InvalidComment", "Comments are limited to 4096 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = ParseMappedAddress(program, request.Address);
        var text = string.IsNullOrWhiteSpace(request.Text) ? null : request.Text.Trim();
        if (UserDeclarations.GetComment(program, address) == text)
            lock (gate) return session.Info;
        var edit = new StagedEdit(session.Info.AnalysisStage, "comment", request.ProgramId, address.ToString(), Text: text);
        return CommitStagedEdit(session, edit, "CommentChanged", () => UserDeclarations.SetComment(program, address, text));
    });

    // The Forms BlockNameInteractor; structured code keeps the labels it was generated with until the analysis is restarted.
    public Task<SessionInfo> SetBlockLabelAsync(SetBlockLabelRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.BlockId) || request.Label?.Length > 128)
            throw new RequestException("InvalidLabel", "Specify a block and a label of at most 128 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireScanned(session);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var (info, program, address) = FindProcedure(session, engine, request.ProcedureId);
        var block = program.Procedures.TryGetValue(address, out var procedure)
            ? procedure.ControlGraph.Blocks.FirstOrDefault(item => item.Id == request.BlockId) : null;
        if (block is null)
            throw new RequestException("UnknownBlock", "The block is not part of this procedure.");
        var label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim();
        if (label is not null && !UserDeclarations.IsBlockLabelAcceptable(block, label))
            throw new RequestException("InvalidLabel", $"'{label}' is not an identifier or conflicts with an existing block label.");
        var edit = new StagedEdit(session.Info.AnalysisStage, "label", info.ProgramId, info.Address, info.Id, Text: label, Block: block.Id);
        return CommitStagedEdit(session, edit, "BlockLabelChanged", () => UserDeclarations.SetBlockLabel(program, block, label));
    });
}
