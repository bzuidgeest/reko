using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// The Windows Forms search results window: one result set at a time from any search (bytes and text, patterns, strings,
// unscanned fragments, what points here, all procedures), with View as code/strings/data and the selection commands of
// AddressSearchResult. Rendering and the marks run in the host.
public sealed partial class MainViewModel
{
    private Func<int, SearchView, Task<SearchPage>>? searchSource;
    private Guid? searchSessionId, searchProgramId;
    private SearchView searchView = SearchView.Default;
    private StringSearchOptions? searchStrings;
    private bool procedureResults;
    private string searchTitle = "Find results";

    public ObservableCollection<object> SelectedSearchItems { get; } = [];
    public string SearchTitle { get => searchTitle; private set => SetProperty(ref searchTitle, value); }
    public SearchView SearchResultView => searchView;
    public bool IsCodeView => searchView == SearchView.Code;
    public bool IsStringsView => searchView == SearchView.Strings;
    public bool IsDataView => searchView == SearchView.Data;
    public IAsyncRelayCommand FindStringsCommand { get; private set; } = null!;
    public IAsyncRelayCommand FindAllProceduresCommand { get; private set; } = null!;
    public IAsyncRelayCommand<string> ViewSearchAsCommand { get; private set; } = null!;
    public IAsyncRelayCommand MarkSearchProceduresCommand { get; private set; } = null!;
    public IAsyncRelayCommand MarkSearchTypeCommand { get; private set; } = null!;
    public IAsyncRelayCommand MarkSearchStringsCommand { get; private set; } = null!;
    public IAsyncRelayCommand SearchWhatPointsHereCommand { get; private set; } = null!;

    private IReadOnlyList<SearchHit> SelectedHits()
    {
        var hits = SelectedSearchItems.OfType<SearchHit>().ToArray();
        return hits.Length > 0 ? hits : SelectedSearchHit is { } hit ? [hit] : [];
    }

    private bool HasAddressSelection() => searchSource is not null && !procedureResults && SelectedHits().Count > 0;

    private void InitializeSearchCommands()
    {
        FindStringsCommand = Command(FindStringsAsync, () => SelectedProgram is not null && dialogs is not null);
        FindAllProceduresCommand = Command(() => StartSearchAsync("All procedures", SearchView.Code,
            (session, program) => (offset, view) => client.SearchMemoryAsync(new(session.Id, program.Id, "", offset,
                ExpectedRevision: session.Revision, Mode: SearchMode.Procedures), token), procedures: true),
            () => SelectedProgram is not null && SelectedSession?.AnalysisStage >= AnalysisStage.Scanned);
        ViewSearchAsCommand = new AsyncRelayCommand<string>(view => ExecuteAsync(async () =>
        {
            searchView = Enum.Parse<SearchView>(view ?? throw new InvalidOperationException("Choose a rendering."));
            await ReloadSearchAsync();
        }, busy: true), _ => IsConnected && !IsBusy && searchSource is not null && !procedureResults);
        // As in AddressSearchResult.QueryStatus: procedures from code results, types from data results, strings from string results.
        MarkSearchProceduresCommand = Command(async () =>
        {
            var (session, program) = SearchTarget();
            await client.MarkProceduresAsync(new(session.Id, program.Id, SelectedHits().Select(hit => hit.Address).ToArray(), null, session.Revision), token);
            await AfterSearchEditAsync($"Marked {SelectedHits().Count} procedure entr(y/ies).");
        }, () => HasAddressSelection() && IsCodeView);
        MarkSearchTypeCommand = Command(async () =>
        {
            var type = await Dialogs.MarkTypeAsync("Hungarian type for the selected results (i32, pch, ab)",
                value => client.CheckTypeAsync(value, token));
            if (string.IsNullOrWhiteSpace(type)) return;
            var (session, program) = SearchTarget();
            await client.MarkTypesAsync(new(session.Id, program.Id, SelectedHits().Select(hit => hit.Address).ToArray(), type.Trim(), session.Revision), token);
            await AfterSearchEditAsync($"Marked {SelectedHits().Count} result(s) as {type.Trim()}.");
        }, () => HasAddressSelection() && IsDataView && dialogs is not null);
        MarkSearchStringsCommand = Command(async () =>
        {
            var (session, program) = SearchTarget();
            await client.MarkStringsAsync(new(session.Id, program.Id, SelectedHits().Select(hit => hit.Address).ToArray(),
                (searchStrings ?? new()) with { Areas = null }, session.Revision), token);
            await AfterSearchEditAsync($"Marked {SelectedHits().Count} string(s).");
        }, () => HasAddressSelection() && IsStringsView);
        SearchWhatPointsHereCommand = Command(async () =>
        {
            var targets = SelectedHits().Select(hit => hit.Address).ToArray();
            await StartReferencesAsync(targets);
        }, () => searchSource is not null && SelectedHits().Count > 0);
        SelectedSearchItems.CollectionChanged += (_, _) => NotifySearchCommands();
    }

    private void NotifySearchCommands()
    {
        foreach (var command in new IRelayCommand?[] { FindStringsCommand, FindAllProceduresCommand, ViewSearchAsCommand,
            MarkSearchProceduresCommand, MarkSearchTypeCommand, MarkSearchStringsCommand, SearchWhatPointsHereCommand })
            command?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsCodeView));
        OnPropertyChanged(nameof(IsStringsView));
        OnPropertyChanged(nameof(IsDataView));
        OnPropertyChanged(nameof(SearchResultView));
    }

    private (SessionInfo Session, ProgramInfo Program) SearchTarget()
    {
        var session = Sessions.FirstOrDefault(item => item.Id == searchSessionId) ?? throw new InvalidOperationException("The search's project is closed.");
        var program = session.Programs.FirstOrDefault(item => item.Id == searchProgramId) ?? throw new InvalidOperationException("The search's program is gone.");
        return (session, program);
    }

    // Starts a result set; the source factory captures the session revision so pages never mix revisions.
    private async Task StartSearchAsync(string title, SearchView view,
        Func<SessionInfo, ProgramInfo, Func<int, SearchView, Task<SearchPage>>> source, bool procedures = false, StringSearchOptions? strings = null)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        searchSessionId = session.Id;
        searchProgramId = program.Id;
        searchView = view;
        searchStrings = strings;
        procedureResults = procedures;
        SearchTitle = title;
        searchFactory = source;
        await ReloadSearchAsync();
        factory.ShowTool("Search");
    }

    private Func<SessionInfo, ProgramInfo, Func<int, SearchView, Task<SearchPage>>>? searchFactory;

    private async Task ReloadSearchAsync()
    {
        var (session, program) = SearchTarget();
        searchSource = searchFactory!(session, program);
        SearchHits.Clear();
        SelectedSearchItems.Clear();
        SelectedSearchHit = null;
        searchOffset = null;
        var generation = ++searchGeneration;
        await ReadSearchPageAsync(0, generation, session);
        NotifySearchCommands();
    }

    private async Task ReadSearchPageAsync(int offset, int generation, SessionInfo session)
    {
        var page = await (searchSource ?? throw new InvalidOperationException("There is no search.")) (offset, searchView);
        if (generation != searchGeneration || SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision)
            return;
        foreach (var hit in page.Items) SearchHits.Add(hit);
        searchOffset = page.NextOffset;
        if (page.View != SearchView.Default) searchView = page.View;
        Status = $"{SearchTitle}: {page.Total} location(s).";
        NotifyCommands();
        NotifySearchCommands();
    }

    // Forms invalidates the result view after marking; the host renders the results again at the new revision.
    private async Task AfterSearchEditAsync(string status)
    {
        await ApplyStateAsync(await client.GetStateAsync(token));
        await ReloadSearchAsync();
        Status = status;
        AppendActivity(status);
    }

    private Task StartReferencesAsync(IReadOnlyList<string> targets) =>
        StartSearchAsync(targets.Count == 1 ? $"What points to {targets[0]}" : $"What points to {targets.Count} addresses", SearchView.Code,
            (session, program) => (offset, view) => client.FindReferencesAsync(new(session.Id, program.Id, targets[0], offset,
                ExpectedRevision: session.Revision, Addresses: targets.Count > 1 ? targets : null, View: view), token));

    private async Task FindStringsAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var segments = await client.GetMemoryMapAsync(session.Id, program.Id, token);
        var options = await Dialogs.FindStringsAsync(preferences?.Data.SearchAreas ?? [], segments,
            areas => client.CheckSearchAreaAsync(new(session.Id, program.Id, areas), token));
        if (options is null) return;
        if (options.Areas is { Length: > 0 } areas) preferences?.RememberSearchArea(areas);
        await StartSearchAsync("Strings", SearchView.Strings, (current, target) => (offset, view) =>
            client.SearchMemoryAsync(new(current.Id, target.Id, "", offset, ExpectedRevision: current.Revision,
                Mode: SearchMode.Strings, Strings: options, View: view), token), strings: options);
    }
}
