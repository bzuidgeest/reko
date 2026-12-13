using Reko.Core;
using Reko.Core.Collections;
using Reko.Core.Loading;
using Reko.Core.Output;
using Reko.Core.Types;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

// The Windows Forms combined code view (CombinedCodeViewInteractor) as virtual documents served by the host.
// The listing follows MixedCodeDataModel: image-map items in address order, one line per instruction of a code block
// and one 16-byte aligned line per data row, preceded by user comments and procedure labels. Its data item nodes merge
// consecutive blocks of one procedure, as MixedCodeDataModel.GetDataItemNodes does. The code pane follows the
// NestedTextModel built from those nodes: each procedure's code with two trailing blank lines (ProcedureCodeModel)
// and each typed global (GlobalDataWriter). The panes are synchronized by node and line fraction, like
// MixedCodeDataView_TopAddressChanged and CodeView_PositionChanged.
public sealed partial class SessionManager
{
    private const int BytesPerListingLine = 16;
    private const int MaximumCachedCodeLines = 400_000;

    private enum ListingRunKind { Comment, Label, Code, Data }

    private sealed class ListingRun
    {
        public int Start;
        public int Count;
        public ListingRunKind Kind;
        public Address Address;
        public string[]? Text;
        public Procedure? Procedure;
        public Address[]? Instructions;
        public IProcessorArchitecture? Architecture;
        public ImageMapItem? Item;
        public int FirstRow;
    }

    private sealed class LayoutNode
    {
        public Address Start, End;
        public Procedure? Procedure;
        public ImageMapItem? Item;
        public int ListingStart, ListingCount;
        public int Code = -1;
    }

    private sealed class CodeNode
    {
        public int Start, Count;
        public int Node;
        public Procedure? Procedure;
        public ImageMapItem? Global;
        public CodeLine[]? Lines;
    }

    private sealed class CodeLayout
    {
        public required long Revision;
        public required Decompiler Engine;
        public required Reko.Core.Program Program;
        public required Guid ProgramId;
        public required IReadOnlyDictionary<(Guid, string), Guid> ProcedureIds;
        public List<ListingRun> Runs = [];
        public int ListingLines;
        public List<LayoutNode> Nodes = [];
        public List<CodeNode> CodeNodes = [];
        public int CodeLines;
        public int CachedCodeLines;
    }

    private static Address AlignDown(Address address, int alignment)
    {
        var linear = address.ToLinear();
        return address - (long) (linear % (ulong) alignment);
    }

    private static int CountMemoryLines(ImageMapItem item)
    {
        if (item.Size == 0) return 0;
        var start = item.Address.ToLinear() / BytesPerListingLine;
        var end = (item.Address.ToLinear() + item.Size + BytesPerListingLine - 1) / BytesPerListingLine;
        return (int) (end - start);
    }

    private static Address AddressOfLine(ImageMapItem item, int row) =>
        row == 0 ? item.Address : AlignDown(item.Address + (long) row * BytesPerListingLine, BytesPerListingLine);

    private static int RowOfAddress(ImageMapItem item, Address address) =>
        (int) ((address - AlignDown(item.Address, BytesPerListingLine)) / BytesPerListingLine);

    private CodeLayout GetLayout(Session session, Decompiler engine, Guid programId, string? segmentAddress)
    {
        var key = $"{programId:N}/{segmentAddress}";
        long revision;
        lock (gate) revision = session.Info.Revision;
        if (session.CodeLayouts.TryGetValue(key, out var cached) && cached.Revision == revision && cached.Engine == engine)
            return cached;
        foreach (var stale in session.CodeLayouts.Where(entry => entry.Value.Revision != revision || entry.Value.Engine != engine).ToArray())
            session.CodeLayouts.Remove(stale.Key);
        var program = FindProgram(session, engine, programId);
        var segment = segmentAddress is null ? null : FindSegment(program, segmentAddress);
        var layout = new CodeLayout
        {
            Revision = revision, Engine = engine, Program = program, ProgramId = programId, ProcedureIds = ProcedureIds(session)
        };
        BuildListing(layout);
        BuildCode(session, layout, segment);
        session.CodeLayouts[key] = layout;
        return layout;
    }

    private static void BuildListing(CodeLayout layout)
    {
        var program = layout.Program;
        var comments = program.User.Annotations.ToDictionary(annotation => annotation.Address, annotation => annotation.Text);
        var line = 0;
        void Add(ListingRun run)
        {
            if (run.Count == 0) return;
            run.Start = line;
            line += run.Count;
            layout.Runs.Add(run);
        }
        void Headers(Address address)
        {
            if (comments.TryGetValue(address, out var comment))
            {
                var text = comment.Split('\n').Select(part => part.TrimEnd('\r')).ToArray();
                Add(new ListingRun { Kind = ListingRunKind.Comment, Count = text.Length, Address = address, Text = text });
            }
            if (program.Procedures.TryGetValue(address, out var entry))
                Add(new ListingRun { Kind = ListingRunKind.Label, Count = 1, Address = address, Procedure = entry });
        }
        LayoutNode? node = null;
        foreach (var item in program.ImageMap.Items.Values)
        {
            var start = line;
            var procedure = item is ImageMapBlock { Block.Procedure: { } owner } ? owner : null;
            if (procedure is not null)
            {
                var architecture = procedure.Architecture;
                var instructions = new List<Address>();
                if (item.Size > 0)
                {
                    foreach (var instruction in program.CreateDisassembler(architecture, item.Address))
                    {
                        if (instruction.Address >= item.EndAddress) break;
                        instructions.Add(instruction.Address);
                        if (instruction.Length <= 0) break;
                    }
                }
                var pending = new List<Address>();
                void Flush()
                {
                    if (pending.Count == 0) return;
                    Add(new ListingRun { Kind = ListingRunKind.Code, Count = pending.Count, Address = pending[0], Instructions = pending.ToArray(),
                        Architecture = architecture, Item = item });
                    pending.Clear();
                }
                foreach (var address in instructions)
                {
                    if (comments.ContainsKey(address) || program.Procedures.ContainsKey(address))
                    {
                        Flush();
                        Headers(address);
                    }
                    pending.Add(address);
                }
                Flush();
            }
            else
            {
                var rows = CountMemoryLines(item);
                var row = 0;
                if (rows > 0) Headers(item.Address);
                foreach (var address in comments.Keys.Where(address => address >= item.Address && address < item.EndAddress).Order())
                {
                    var at = RowOfAddress(item, address);
                    if (at <= 0 || at >= rows || AddressOfLine(item, at) != address) continue;
                    Add(new ListingRun { Kind = ListingRunKind.Data, Count = at - row, Address = AddressOfLine(item, row), Item = item, FirstRow = row });
                    Headers(address);
                    row = at;
                }
                Add(new ListingRun { Kind = ListingRunKind.Data, Count = rows - row, Address = AddressOfLine(item, row), Item = item, FirstRow = row });
            }
            var count = line - start;
            if (node is null || node.Procedure != procedure || procedure is null)
            {
                node = new LayoutNode { Start = item.Address, End = item.EndAddress, Procedure = procedure, Item = item, ListingStart = start, ListingCount = count };
                layout.Nodes.Add(node);
            }
            else
            {
                node.ListingCount += count;
                node.End = item.EndAddress;
            }
        }
        layout.ListingLines = line;
    }

    private void BuildCode(Session session, CodeLayout layout, ImageSegment? segment)
    {
        var shown = new Dictionary<Procedure, int>();
        var line = 0;
        for (var index = 0; index < layout.Nodes.Count; ++index)
        {
            var node = layout.Nodes[index];
            if (segment is not null && !segment.IsInRange(node.Start))
                continue;
            CodeNode code;
            if (node.Procedure is { } procedure)
            {
                // Forms shows procedures only in procedure views; a procedure split by data keeps one code node.
                if (segment is not null) continue;
                if (shown.TryGetValue(procedure, out var existing)) { node.Code = existing; continue; }
                code = new CodeNode { Node = index, Procedure = procedure };
                shown[procedure] = layout.CodeNodes.Count;
            }
            else if (node.Item is { } item && item.DataType is not UnknownType && item.DataType is not null)
                code = new CodeNode { Node = index, Global = item };
            else
                continue;
            var lines = RenderCodeNode(session, layout, code);
            code.Start = line;
            code.Count = lines.Length;
            if (layout.CachedCodeLines + lines.Length <= MaximumCachedCodeLines)
            {
                code.Lines = lines;
                layout.CachedCodeLines += lines.Length;
            }
            node.Code = layout.CodeNodes.Count;
            layout.CodeNodes.Add(code);
            line += lines.Length;
        }
        layout.CodeLines = line;
    }

    private CodeLine[] RenderCodeNode(Session session, CodeLayout layout, CodeNode code)
    {
        var formatter = CodeFormatter();
        Guid? procedureId = null;
        if (code.Procedure is { } procedure)
        {
            new AbsynCodeFormatter(formatter).Write(procedure);
            procedureId = layout.ProcedureIds.TryGetValue((layout.ProgramId, procedure.EntryAddress.ToString()), out var id) ? id : null;
        }
        else
        {
            var item = code.Global!;
            formatter.Begin(item.Address);
            new GlobalDataWriter(layout.Program, formatter, false, false,
                    session.Services ?? throw new InvalidOperationException("The session engine has no services."))
                .WriteGlobalVariable(item.Address, item.DataType, item.Name ?? "<unnamed>");
            formatter.WriteLine("");
        }
        var lines = ToCodeLines(layout.Program, layout.ProgramId, layout.ProcedureIds, formatter.GetStyledLines())
            .Select(line => line with { ProcedureId = procedureId }).ToList();
        if (code.Procedure is not null)
            lines.AddRange(Enumerable.Repeat(new CodeLine([], null, null, procedureId), 2));
        return lines.ToArray();
    }

    private static int FindByStart<T>(IReadOnlyList<T> items, int line, Func<T, int> start)
    {
        int low = 0, high = items.Count - 1, found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (start(items[middle]) <= line) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return found;
    }

    private static CodeLine ListingLine(CodeLayout layout, int line)
    {
        var program = layout.Program;
        var run = layout.Runs[FindByStart(layout.Runs, line, run => run.Start)];
        var offset = line - run.Start;
        switch (run.Kind)
        {
        case ListingRunKind.Comment:
            return new([new("; " + run.Text![offset], "comment")], run.Address.ToString(), "comment");
        case ListingRunKind.Label:
            return ProcedureLabel(program, layout.ProgramId, layout.ProcedureIds, run.Procedure!, run.Address);
        case ListingRunKind.Code:
            var lines = new List<CodeLine>();
            ListCode(program, run.Architecture!, run.Instructions![offset], lines);
            return lines[0];
        default:
            var item = run.Item!;
            var row = run.FirstRow + offset;
            var address = AddressOfLine(item, row);
            var end = row + 1 < CountMemoryLines(item) ? AddressOfLine(item, row + 1) : item.EndAddress;
            var kind = item.DataType is UnknownType ? "unknown" : "data";
            if (program.SegmentMap.TryFindSegment(address, out var segment) && segment.MemoryArea is { } memory
                && memory.IsValidAddress(address) && program.TryCreateImageReader(program.Architecture, address, end - address, out var reader))
            {
                var output = new ListingOutput();
                memory.Formatter.RenderLine(reader, program.TextEncoding, output);
                return new(output.Spans.ToArray(), address.ToString(), kind);
            }
            return new([new(address.ToString(), "address", address.ToString(), "address"), new(" ??", "data")], address.ToString(), kind);
        }
    }

    private CodeLine[] CodeLines(Session session, CodeLayout layout, int offset, int count)
    {
        var result = new List<CodeLine>(count);
        var index = FindByStart(layout.CodeNodes, offset, node => node.Start);
        while (index >= 0 && index < layout.CodeNodes.Count && result.Count < count)
        {
            var node = layout.CodeNodes[index];
            var lines = node.Lines ?? RenderCodeNode(session, layout, node);
            var first = Math.Max(0, offset + result.Count - node.Start);
            result.AddRange(lines.Skip(first).Take(count - result.Count));
            ++index;
        }
        return result.ToArray();
    }

    private (CodeLayout Layout, Session Session) OpenLayout(Guid sessionId, Guid programId, string? segmentAddress, long? expectedRevision)
    {
        var session = FindSession(sessionId);
        lock (gate) CheckRevision(session, expectedRevision);
        var engine = EnsureCurrentStage(session);
        return (GetLayout(session, engine, programId, segmentAddress), session);
    }

    public Task<CodeViewInfo> GetCodeViewAsync(CodeViewRequest request) => OnEngine(() =>
    {
        var (layout, session) = OpenLayout(request.SessionId, request.ProgramId, request.SegmentAddress, request.ExpectedRevision);
        lock (gate) return new CodeViewInfo(layout.ListingLines, layout.CodeLines, session.Info.AnalysisStage, layout.Revision);
    });

    public Task<CodeText> GetCodeViewLinesAsync(CodeViewLinesRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 1000);
        if (!Enum.IsDefined(request.Pane))
            throw new RequestException("InvalidRange", "Unknown code view pane.");
        var (layout, _) = OpenLayout(request.SessionId, request.ProgramId, request.SegmentAddress, request.ExpectedRevision);
        var total = request.Pane == CodePane.Listing ? layout.ListingLines : layout.CodeLines;
        if (request.Offset > total)
            throw new RequestException("InvalidRange", "The offset exceeds the line count.");
        var count = Math.Min(request.Count, total - request.Offset);
        var lines = request.Pane == CodePane.Listing
            ? Enumerable.Range(request.Offset, count).Select(line => ListingLine(layout, line)).ToArray()
            : CodeLines(FindSession(request.SessionId), layout, request.Offset, count);
        var next = request.Offset + lines.Length;
        return new CodeText(lines, request.Offset, total, next < total ? next : null, layout.Revision);
    });

    // The Forms SelectedAddress setter: the listing shows the first line at the address and the code pane follows it.
    public Task<CodeViewPosition> LocateInCodeViewAsync(CodeViewLocateRequest request) => OnEngine(() =>
    {
        var (layout, _) = OpenLayout(request.SessionId, request.ProgramId, request.SegmentAddress, request.ExpectedRevision);
        var address = ParseAddress(layout.Program, request.Address);
        return PositionFromListing(layout, ListingLineOf(layout, address));
    });

    public Task<CodeViewPosition> SyncCodeViewAsync(CodeViewSyncRequest request) => OnEngine(() =>
    {
        var (layout, _) = OpenLayout(request.SessionId, request.ProgramId, request.SegmentAddress, request.ExpectedRevision);
        if (request.Pane == CodePane.Listing)
            return PositionFromListing(layout, Math.Clamp(request.Line, 0, Math.Max(0, layout.ListingLines - 1)));
        if (layout.CodeNodes.Count == 0)
            return new CodeViewPosition(0, 0, null, null, null, layout.Revision);
        var codeLine = Math.Clamp(request.Line, 0, Math.Max(0, layout.CodeLines - 1));
        var code = layout.CodeNodes[Math.Max(0, FindByStart(layout.CodeNodes, codeLine, node => node.Start))];
        var node = layout.Nodes[code.Node];
        var listing = node.ListingStart + (int) ((long) node.ListingCount * (codeLine - code.Start) / Math.Max(1, code.Count));
        listing = Math.Clamp(listing, 0, Math.Max(0, layout.ListingLines - 1));
        return Position(layout, listing, codeLine);
    });

    private static int ListingLineOf(CodeLayout layout, Address address)
    {
        if (layout.Runs.Count == 0) return 0;
        int low = 0, high = layout.Runs.Count - 1, found = 0;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (layout.Runs[middle].Address <= address) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        while (found > 0 && layout.Runs[found - 1].Address == layout.Runs[found].Address && layout.Runs[found].Address == address)
            --found;
        var run = layout.Runs[found];
        return run.Kind switch
        {
            ListingRunKind.Code => run.Start + Math.Max(0, Array.FindLastIndex(run.Instructions!, instruction => instruction <= address)),
            ListingRunKind.Data => run.Start + Math.Clamp(RowOfAddress(run.Item!, address) - run.FirstRow, 0, run.Count - 1),
            _ => run.Start
        };
    }

    private CodeViewPosition PositionFromListing(CodeLayout layout, int listing)
    {
        if (layout.Nodes.Count == 0 || layout.CodeNodes.Count == 0)
            return Position(layout, listing, 0);
        var index = Math.Max(0, FindByStart(layout.Nodes, listing, node => node.ListingStart));
        while (index >= 0 && layout.Nodes[index].Code < 0) --index;
        if (index < 0)
            return Position(layout, listing, 0);
        var node = layout.Nodes[index];
        var code = layout.CodeNodes[node.Code];
        var inside = listing < node.ListingStart + node.ListingCount;
        var line = inside
            ? code.Start + (int) ((long) (listing - node.ListingStart) * code.Count / Math.Max(1, node.ListingCount))
            : code.Start + code.Count;
        return Position(layout, listing, Math.Clamp(line, 0, Math.Max(0, layout.CodeLines - 1)));
    }

    private static CodeViewPosition Position(CodeLayout layout, int listing, int codeLine)
    {
        var address = layout.ListingLines == 0 ? null : ListingLine(layout, listing).Address;
        var code = layout.CodeNodes.Count == 0 ? null : layout.CodeNodes[Math.Max(0, FindByStart(layout.CodeNodes, codeLine, node => node.Start))];
        Guid? id = code?.Procedure is { } procedure
            && layout.ProcedureIds.TryGetValue((layout.ProgramId, procedure.EntryAddress.ToString()), out var found) ? found : null;
        return new CodeViewPosition(listing, codeLine, address, id, code?.Procedure?.Name, layout.Revision);
    }
}
