using System.Text;
using Reko.Core;
using Reko.Core.Collections;
using Reko.Core.Loading;
using Reko.Core.Memory;
using Reko.Core.Types;
using Reko.Modern.Protocol;
using Reko.Scanning;

namespace Reko.Modern.Host;

// The Windows Forms search results (AddressSearchResult, ProcedureSearchResult and the Find strings dialog), the imports
// list (ViewImportsPane) and resource previews (ResourceEditorInteractor), shared by every frontend.
public sealed partial class SessionManager
{
    private const int MaximumSearchHits = 100_000;

    private sealed record HitList(AddressSearchHit[] Hits, AddressSearchDetails Details, SearchView View);

    private static StringFinderCriteria StringCriteria(Reko.Core.Program program, StringSearchOptions options)
    {
        if (!Enum.IsDefined(options.Characters) || !Enum.IsDefined(options.Layout) || options.MinimumLength is < 1 or > 4096)
            throw new RequestException("InvalidQuery", "Choose a character size, a string layout and a minimum length between 1 and 4096.");
        List<SearchArea>? areas = null;
        if (!string.IsNullOrWhiteSpace(options.Areas) && !SearchArea.TryParse(program, options.Areas, out areas))
            throw new RequestException("InvalidSearchArea", "Use segment names and [begin-end] address ranges separated by commas.");
        return StringFinderCriteriaFactory.Create((StringCharacterType) options.Characters, (StringLayout) options.Layout,
            options.MinimumLength, areas);
    }

    private static AddressSearchDetails Details(SearchView view, StringFinderCriteria? criteria) => view switch
    {
        SearchView.Code => new CodeSearchDetails(),
        SearchView.Data => new DataSearchDetails(),
        // Forms renders other searches as strings with ASCII, NUL-terminated criteria.
        _ => new StringSearchDetails(criteria ?? StringFinderCriteriaFactory.Create(StringCharacterType.Ascii, StringLayout.NullTerminated, 0, null)),
    };

    private static string HitKind(Reko.Core.Program program, Address address) =>
        !program.ImageMap.TryFindItem(address, out var item) || item.DataType is UnknownType ? "unknown"
        : item is ImageMapBlock || item.DataType is CodeType ? "code" : "data";

    private static SearchPage Render(Session session, Reko.Core.Program program, HitList list, int offset, int count)
    {
        if (offset > list.Hits.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the result count.");
        var items = list.Hits.Skip(offset).Take(count).Select(hit =>
        {
            program.ImageMap.TryFindItem(hit.Address, out var item);
            return new SearchHit(hit.Address.ToString(), list.Details.RenderHit(hit), item?.DataType?.ToString() ?? "<null>",
                HitKind(program, hit.Address), hit.Length, null, program.Name);
        }).ToArray();
        var next = offset + items.Length;
        return new SearchPage(items, list.Hits.Length, next < list.Hits.Length ? next : null, session.Info.Revision, list.View);
    }

    private static void Limit(int count)
    {
        if (count > MaximumSearchHits)
            throw new RequestException("SearchLimitExceeded", $"The search matched more than {MaximumSearchHits} locations.");
    }

    public Task<SearchPage> SearchMemoryAsync(SearchRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        if (!Enum.IsDefined(request.Mode) || !Enum.IsDefined(request.View))
            throw new RequestException("InvalidQuery", "Unknown search mode or rendering.");
        if (request.Mode is SearchMode.Text or SearchMode.Pattern && (string.IsNullOrEmpty(request.Query) || request.Query.Length > 256))
            throw new RequestException("InvalidQuery", "Search text must contain between 1 and 256 characters.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        if (request.Mode is SearchMode.Unscanned or SearchMode.Procedures)
            RequireScanned(session);
        var engine = request.Mode is SearchMode.Text or SearchMode.Pattern ? EnsureEngine(session) : EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        if (request.Mode == SearchMode.Procedures)
            return Procedures(session, program, request);
        StringFinderCriteria? criteria = null;
        AddressSearchHit[] hits;
        SearchView defaultView;
        switch (request.Mode)
        {
        case SearchMode.Strings:
            criteria = StringCriteria(program, request.Strings ?? new());
            hits = new StringFinder(program).FindStrings(criteria).Take(MaximumSearchHits + 1).ToArray();
            defaultView = SearchView.Strings;
            break;
        case SearchMode.Unscanned:
            // Forms' Show unscanned fragments renders the fragments as code.
            hits = program.ImageMap.Items.Values.Where(item => item.DataType is UnknownType && item.Size > 0)
                .Select(item => new AddressSearchHit(program, item.Address, (int) Math.Min(int.MaxValue, item.Size))).ToArray();
            defaultView = SearchView.Code;
            break;
        case SearchMode.Pattern:
            hits = PatternHits(program, request.Query);
            defaultView = SearchView.Data;
            break;
        default:
            hits = TextHits(program, request.Query);
            defaultView = SearchView.Data;
            break;
        }
        Limit(hits.Length);
        var view = request.View == SearchView.Default ? defaultView : request.View;
        lock (gate) return Render(session, program, new HitList(hits, Details(view, criteria), view), request.Offset, request.Count);
    });

    private SearchPage Procedures(Session session, Reko.Core.Program program, SearchRequest request)
    {
        ProcedureInfo[] procedures;
        lock (gate) procedures = session.Procedures.Where(procedure => procedure.ProgramId == request.ProgramId).ToArray();
        if (request.Offset > procedures.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the result count.");
        var items = procedures.Skip(request.Offset).Take(request.Count)
            .Select(procedure => new SearchHit(procedure.Address, procedure.Name, "procedure", "code", 0, procedure.Id, program.Name)).ToArray();
        var next = request.Offset + items.Length;
        lock (gate) return new SearchPage(items, procedures.Length, next < procedures.Length ? next : null, session.Info.Revision, SearchView.Code);
    }

    private static IEnumerable<(ImageSegment Segment, ByteMemoryArea Memory, int Offset, int Length)> SearchableAreas(Reko.Core.Program program)
    {
        const long maximumScan = 64 * 1024 * 1024;
        var areas = program.SegmentMap.Segments.Values
            .Where(segment => segment.MemoryArea is ByteMemoryArea && segment.ContentSize > 0)
            .Select(segment =>
            {
                var memory = (ByteMemoryArea) segment.MemoryArea!;
                var offset = segment.Address.ToLinear() - memory.BaseAddress.ToLinear();
                var length = offset >= (ulong) memory.Bytes.Length ? 0
                    : (int) Math.Min((ulong) memory.Bytes.Length - offset, (ulong) segment.ContentSize);
                return (Segment: segment, Memory: memory, Offset: checked((int) offset), Length: length);
            })
            .Where(area => area.Length > 0)
            .ToArray();
        if (areas.Sum(area => (long) area.Length) > maximumScan)
            throw new RequestException("SearchLimitExceeded", $"Search is limited to {maximumScan} mapped bytes per request.");
        return areas;
    }

    private static AddressSearchHit[] TextHits(Reko.Core.Program program, string query)
    {
        byte[] pattern;
        if (query.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
        {
            try { pattern = Convert.FromHexString(query[4..].Replace(" ", "").Replace("-", "")); }
            catch (FormatException exception)
            {
                throw new RequestException("InvalidQuery", $"Hex searches require pairs of hexadecimal digits: {exception.Message}");
            }
        }
        else
            pattern = Encoding.UTF8.GetBytes(query);
        if (pattern.Length == 0 || pattern.Length > 256)
            throw new RequestException("InvalidQuery", "The encoded search pattern must contain between 1 and 256 bytes.");
        var hits = new List<AddressSearchHit>();
        foreach (var area in SearchableAreas(program))
        {
            var bytes = area.Memory.Bytes.AsSpan(area.Offset, area.Length);
            for (var position = 0; position <= bytes.Length - pattern.Length; ++position)
            {
                var match = bytes[position..].IndexOf(pattern);
                if (match < 0) break;
                position += match;
                hits.Add(new AddressSearchHit(program, area.Segment.Address + position, pattern.Length));
                Limit(hits.Count);
            }
        }
        return hits.ToArray();
    }

    // Forms' Find selected pattern search.
    private static AddressSearchHit[] PatternHits(Reko.Core.Program program, string query)
    {
        Reko.Core.Dfa.Automaton? automaton;
        try { automaton = Reko.Core.Dfa.Automaton.CreateFromPattern(query); }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new RequestException("InvalidQuery", $"Invalid byte pattern: {exception.Message}");
        }
        if (automaton is null)
            throw new RequestException("InvalidQuery", "Invalid byte pattern; use hexadecimal bytes, ? wildcards, *, + and alternatives.");
        var hits = new List<AddressSearchHit>();
        foreach (var area in SearchableAreas(program))
        {
            foreach (var offset in automaton.GetMatches(area.Memory.Bytes, area.Offset, area.Offset + area.Length))
            {
                hits.Add(new AddressSearchHit(program, area.Memory.BaseAddress + offset, 0));
                Limit(hits.Count);
            }
        }
        return hits.ToArray();
    }

    public Task<SearchAreaCheck> CheckSearchAreaAsync(SearchAreaRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        if (string.IsNullOrWhiteSpace(request.Areas))
            return new SearchAreaCheck(true, "", null);
        return SearchArea.TryParse(program, request.Areas, out var areas)
            ? new SearchAreaCheck(true, SearchArea.Format(areas), null)
            : new SearchAreaCheck(false, null, "Invalid range syntax.");
    });

    // Forms' Find what points here (Cmd_ViewWhatPointsHere), for one or several selected addresses.
    public Task<SearchPage> FindReferencesAsync(ReferencesRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        if (!Enum.IsDefined(request.View) || request.Addresses?.Count > 1000)
            throw new RequestException("InvalidQuery", "Specify at most 1000 addresses and a known rendering.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var targets = (request.Addresses is { Count: > 0 } addresses ? addresses : [request.Address])
            .Select(address => ParseAddress(program, address)).ToArray();
        if (!program.TryCreateImageReader(program.Architecture, program.SegmentMap.BaseAddress, out var reader))
            throw new RequestException("UnsupportedMemory", "Cannot read this program's image to find references.");
        var hits = program.Architecture.CreatePointerScanner(program.SegmentMap, reader, targets, PointerScannerFlags.All)
            .Distinct().Take(MaximumSearchHits).Select(address => new AddressSearchHit(program, address, 0)).ToArray();
        var view = request.View == SearchView.Default ? SearchView.Code : request.View;
        lock (gate) return Render(session, program, new HitList(hits, Details(view, null), view), request.Offset, request.Count);
    });

    private static Address[] ParseAddresses(Reko.Core.Program program, IReadOnlyList<string>? addresses)
    {
        if (addresses is not { Count: > 0 and <= 10000 })
            throw new RequestException("InvalidRange", "Select between 1 and 10000 addresses.");
        return addresses.Select(address => ParseMappedAddress(program, address)).Distinct().ToArray();
    }

    // AddressSearchResult.MarkProcedures: marks every selected hit as a procedure entry.
    public Task<SessionInfo> MarkProceduresAsync(MarkProceduresRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var stage = session.Info.AnalysisStage;
        if (stage >= AnalysisStage.Analyzed)
            throw new RequestException("AnalysisCompleted", "Mark procedures before data flow analysis, or restart the analysis first.");
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        if (request.Architecture is { } architecture && !program.Architectures.ContainsKey(architecture))
            throw new RequestException("UnknownArchitecture", $"The program has no {architecture} architecture.");
        var edits = ParseAddresses(program, request.Addresses).Where(address => !program.Procedures.ContainsKey(address))
            .Select(address => new StagedEdit(stage, "markProcedure", request.ProgramId, address.ToString(), Text: request.Architecture)).ToArray();
        if (edits.Length == 0)
            lock (gate) return session.Info;
        return CommitStagedEdits(session, edits, "ProceduresMarked", () =>
        {
            foreach (var edit in edits) ApplyEdit(session, program, engine, edit);
            if (stage == AnalysisStage.Scanned)
                session.Procedures = CaptureProcedures(session, engine);
        });
    });

    // AddressSearchResult.MarkType: gives every selected hit the same Hungarian-notation type.
    public Task<SessionInfo> MarkTypesAsync(MarkTypesRequest request) => OnEngine(() =>
    {
        if (string.IsNullOrWhiteSpace(request.Type) || request.Type.Length > 256)
            throw new RequestException("InvalidType", "Use a Hungarian-notation type of at most 256 characters.");
        var parsed = HungarianParser.Parse(request.Type)
            ?? throw new RequestException("InvalidType", "Use a Hungarian-notation type such as i32, pch or ab.");
        try { parsed.Accept(new Reko.Core.Serialization.DataTypeSerializer()); }
        catch (NotImplementedException)
        {
            throw new RequestException("InvalidType", "The type has an unknown part and cannot be stored in the project.");
        }
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var edits = ParseAddresses(program, request.Addresses)
            .Select(address => new StagedEdit(session.Info.AnalysisStage, "markType", request.ProgramId, address.ToString(), Text: request.Type)).ToArray();
        return CommitStagedEdits(session, edits, "TypesMarked", () =>
        {
            foreach (var edit in edits) ApplyEdit(session, program, engine, edit);
        });
    });

    // AddressSearchResult.MarkStrings: types every selected hit with the string type of the string search.
    public Task<SessionInfo> MarkStringsAsync(MarkStringsRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var options = request.Options ?? new();
        StringCriteria(program, options with { Areas = null });
        var edits = ParseAddresses(program, request.Addresses)
            .Select(address => new StagedEdit(session.Info.AnalysisStage, "markString", request.ProgramId, address.ToString(),
                Text: $"{options.Characters}|{options.Layout}")).ToArray();
        return CommitStagedEdits(session, edits, "StringsMarked", () =>
        {
            foreach (var edit in edits) ApplyEdit(session, program, engine, edit);
        });
    });

    private static void ApplyMarkString(Reko.Core.Program program, StagedEdit edit)
    {
        var parts = edit.Text!.Split('|');
        var criteria = StringFinderCriteriaFactory.Create(Enum.Parse<StringCharacterType>(MapCharacters(parts[0])),
            Enum.Parse<StringLayout>(parts[1]), 1, null);
        program.AddUserGlobalItem(program.Architecture, ParseAddress(program, edit.Address!), criteria.StringType);
    }

    private static string MapCharacters(string protocolName) => protocolName switch
    {
        nameof(StringCharacters.Utf16LittleEndian) => nameof(StringCharacterType.Utf16LittleEndian),
        nameof(StringCharacters.Utf16BigEndian) => nameof(StringCharacterType.Utf16BigEndian),
        _ => nameof(StringCharacterType.Ascii),
    };

    // ViewImportsPane: sortable by address, module or name, with ordinals resolved through the dynamic linker.
    public Task<ImportPage> GetImportsAsync(ImportListRequest request) => OnEngine(() =>
    {
        ValidateRange(request.Offset, request.Count, 200);
        if (!Enum.IsDefined(request.SortBy))
            throw new RequestException("InvalidQuery", "Unknown import sort column.");
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var engine = EnsureEngine(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var imports = program.ImportReferences.Values
            .Order(new ImportReferenceComparer((ImportSortColumn) request.SortBy, request.Descending)).ToArray();
        if (request.Offset > imports.Length)
            throw new RequestException("InvalidRange", "The offset exceeds the import count.");
        var linker = new DynamicLinker(engine.Project, program, new EngineListener());
        var items = imports.Skip(request.Offset).Take(request.Count).Select(import => new ImportInfo(import.ReferenceAddress.ToString(),
            import.ModuleName, import switch
            {
                OrdinalImportReference ordinal => OrdinalName(linker, ordinal),
                NamedImportReference named => named.ImportName,
                _ => import.EntryName
            })).ToArray();
        var next = request.Offset + items.Length;
        lock (gate) return new ImportPage(items, imports.Length, next < imports.Length ? next : null, session.Info.Revision);
    });

    private static string OrdinalName(DynamicLinker linker, OrdinalImportReference ordinal)
    {
        string? name = null;
        try { name = linker.ResolveService(ordinal.ModuleName, ordinal.Ordinal)?.Name; }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException
            or FileNotFoundException or NotSupportedException) { }
        return name is null ? ordinal.Ordinal.ToString() : $"{ordinal.Ordinal} ({name})";
    }

    public Task<ResourcePreviewInfo> PreviewResourceAsync(ResourceRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureEngine(session), request.ProgramId);
        var resource = FlattenResources(request.ProgramId, program.Resources).FirstOrDefault(item => item.Info.Id == request.ResourceId);
        if (resource.Instance is null)
            throw new RequestException("UnknownResource", "The resource ID does not belong to this program.");
        var preview = ResourceDecoder.Decode(resource.Instance);
        if (preview.Image?.Length > 16 * 1024 * 1024)
            preview = preview with { Kind = ResourcePreviewKind.Binary, Image = null, Description = "The image exceeds 16 MiB." };
        lock (gate)
            return new ResourcePreviewInfo(request.ResourceId, preview.Kind.ToString(), preview.Description, preview.Image, preview.ImageFormat,
                preview.Text, (preview.Entries ?? []).Select(entry => new ResourceEntry(entry.Key, entry.Value)).ToArray(), session.Info.Revision);
    });
}
