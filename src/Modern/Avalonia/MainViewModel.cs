using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly HostClient client;
    private readonly Func<Task<string?>> chooseBinary;
    private readonly Func<FormatCatalog, Task<RawImageOptions?>>? chooseRawOptions;
    private readonly Func<string, Task<string?>>? chooseProjectPath;
    private readonly WorkspacePreferences? preferences;
    private readonly IWorkspaceDialogs? dialogs;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private WorkspaceLayout factory;
    private IRootDock layout;
    private Task? watching;
    private StateSnapshot? deferred;
    private SessionInfo? selectedSession;
    private ProcedureInfo? selectedProcedure;
    private OutputInfo? selectedOutput;
    private ProgramInfo? selectedProgram;
    private MemoryRegionInfo? selectedRegion;
    private SearchHit? selectedSearchHit;
    private CallGraphNode? selectedCallGraphNode;
    private ResourceInfo? selectedResource;
    private DiagnosticInfo? selectedDiagnostic;
    private Guid? activeJob;
    private int? procedureOffset;
    private int? searchOffset;
    private int? callGraphOffset;
    private int? resourceOffset;
    private readonly HashSet<CallGraphEdge> graphEdges = [];
    private bool isBusy;
    private bool connected;
    private bool disposed;
    private bool extractResources;
    private string status = "Connecting to host...";
    private string activity = "";
    private string address = "";
    private string renameText = "";
    private string signatureText = "";
    private string searchQuery = "";
    private int searchGeneration;
    private string callGraphText = "";
    private ProjectNode? selectedProjectNode;
    private string procedureFilter = "";
    private string procedureSummary = "No procedures loaded.";
    private CancellationTokenSource? procedureFilterDelay;
    private int procedureQueryGeneration;
    private bool proceduresReady;

    public MainViewModel(HostClient client, Func<Task<string?>> chooseBinary,
        Func<FormatCatalog, Task<RawImageOptions?>>? chooseRawOptions = null,
        Func<string, Task<string?>>? chooseProjectPath = null, WorkspacePreferences? preferences = null,
        IWorkspaceDialogs? dialogs = null)
    {
        this.dialogs = dialogs;
        this.client = client;
        this.chooseBinary = chooseBinary;
        this.chooseRawOptions = chooseRawOptions;
        this.chooseProjectPath = chooseProjectPath;
        this.preferences = preferences;
        hiddenStartProjects = new(preferences?.Data.HiddenStartProjects ?? []);
        token = lifetime.Token;
        factory = new WorkspaceLayout(this);
        layout = factory.CreateLayout();
        factory.InitLayout(layout);
        OpenCommand = Command(OpenAsync, () => true);
        OpenRecentCommand = new AsyncRelayCommand<RecentInput>(
            item => ExecuteAsync(() => OpenInputAsync(item ?? throw new InvalidOperationException("Select a recent file.")), busy: true),
            item => item is not null && IsConnected && !IsBusy);
        foreach (var item in preferences?.Data.RecentInputs ?? []) RecentInputs.Add(item);
        OpenRawCommand = Command(OpenRawAsync, () => chooseRawOptions is not null);
        SaveProjectCommand = Command(() => SaveAsync(forceChoose: false),
            () => SelectedSession is { } session && (session.ProjectPath is not null || chooseProjectPath is not null));
        RefreshCommand = Command(async () => await ApplyStateAsync(await client.GetStateAsync(token)), () => true);
        DecompileCommand = Command(DecompileAsync, () => SelectedSession is { AnalysisStage: not AnalysisStage.Completed } && activeJob is null);
        ScanCommand = Command(ScanAsync, () => SelectedSession is { JobId: null, AnalysisStage: AnalysisStage.Initial });
        CancelCommand = new AsyncRelayCommand(() => ExecuteAsync(CancelAsync), () => activeJob is not null && IsConnected);
        NavigateProcedureCommand = Command(NavigateProcedureAsync, () => SelectedProcedure is not null);
        OpenProcedureCommand = Command(OpenProcedureAsync, () => SelectedProcedure is not null && SelectedSession?.AnalysisStage >= AnalysisStage.Scanned);
        RenameCommand = Command(RenameAsync, () => SelectedProcedure is not null && SelectedSession?.AnalysisStage == AnalysisStage.Completed && !string.IsNullOrWhiteSpace(RenameText));
        MoreProceduresCommand = Command(MoreProceduresAsync, () => procedureOffset is not null);
        OpenOutputCommand = Command(OpenOutputAsync, () => SelectedOutput is not null);
        MemoryMapCommand = Command(MemoryMapAsync, () => SelectedProgram is not null);
        MemoryCommand = Command(MemoryAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(Address));
        DisassemblyCommand = Command(DisassemblyAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(Address));
        EditSignatureCommand = Command(EditSignatureAsync, () => SelectedProcedure is not null && SelectedSession?.AnalysisStage == AnalysisStage.Completed && !string.IsNullOrWhiteSpace(SignatureText));
        SetAnalysisOptionsCommand = Command(SetAnalysisOptionsAsync, () => SelectedSession is { JobId: null });
        SearchMemoryCommand = Command(SearchMemoryAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(SearchQuery));
        MoreSearchResultsCommand = Command(MoreSearchResultsAsync, () => searchOffset is not null);
        OpenSearchResultCommand = Command(OpenSearchResultAsync, () => SelectedSearchHit is not null);
        NextSearchResultCommand = Command(() => NavigateSearchResultAsync(1), () => SearchHits.Count > 0);
        PreviousSearchResultCommand = Command(() => NavigateSearchResultAsync(-1), () => SearchHits.Count > 0);
        LoadCallGraphCommand = Command(LoadCallGraphAsync, () => SelectedProgram is not null && SelectedSession?.AnalysisStage >= AnalysisStage.Scanned);
        MoreCallGraphCommand = Command(MoreCallGraphAsync, () => callGraphOffset is not null);
        OpenCallGraphProcedureCommand = Command(OpenCallGraphProcedureAsync, () => SelectedCallGraphNode is not null);
        LoadResourcesCommand = Command(LoadResourcesAsync, () => SelectedProgram is not null);
        MoreResourcesCommand = Command(MoreResourcesAsync, () => resourceOffset is not null);
        OpenResourceCommand = Command(OpenResourceAsync, () => SelectedResource is not null);
        diagnosticFilter = preferences?.Data.DiagnosticFilter ?? new();
        NavigateDiagnosticCommand = Command(NavigateDiagnosticAsync, () => SelectedDiagnostic?.Target is
            { Path: not null } or { Address: not null, ProgramId: not null });
        FilterDiagnosticsCommand = Command(FilterDiagnosticsAsync, () => true);
        DiagnosticStackCommand = Command(OpenDiagnosticStackAsync, () => SelectedDiagnostic?.Target?.Frames is { Count: > 0 });
        CopyDiagnosticsCommand = Command(CopyDiagnosticsAsync, () => SelectedDiagnostic is not null);
        SelectDiagnosticsCommand = new RelayCommand(() =>
        {
            SelectedDiagnosticItems.Clear();
            foreach (var diagnostic in Diagnostics) SelectedDiagnosticItems.Add(diagnostic);
        });
        OpenProjectNodeCommand = Command(OpenProjectNodeAsync, () => SelectedProjectNode is not null);
        ProjectPropertiesCommand = Command(ShowProjectPropertiesAsync, () => SelectedProjectNode is not null);
        AddBinaryCommand = Command(() => AddProjectInputAsync(ProjectInputKind.Binary), CanEditProjectInputs);
        AddMetadataCommand = Command(() => AddProjectInputAsync(ProjectInputKind.Metadata), CanEditProjectInputs);
        AddScriptCommand = Command(() => AddProjectInputAsync(ProjectInputKind.Script), CanEditScripts);
        RemoveProjectInputCommand = Command(RemoveProjectInputAsync, () =>
            SelectedProjectNode is { Kind: "Program" or "MetadataFile" or "ScriptFile" } node
            && node.SessionId == SelectedSession?.Id && (node.Kind == "ScriptFile" ? CanEditScripts() : CanEditProjectInputs()));
        OpenImportsCommand = Command(OpenImportsAsync, () => SelectedProgram is not null);
        ShowToolCommand = new RelayCommand<string>(id => factory.ShowTool(id ?? throw new InvalidOperationException("Select a tool.")));
        ShowSearchCommand = new RelayCommand(() => factory.ShowTool("Search"));
        CollapseProjectCommand = new RelayCommand(() =>
        {
            foreach (var node in ProjectNodes) node.IsExpanded = false;
        });
        ResetLayoutCommand = new RelayCommand(ResetLayout);
        CloseAllDocumentsCommand = new RelayCommand(CloseAllDocuments);
        InitializeWorkspaceCommands();
        InitializeCodeCommands();
        InitializeSearchCommands();
    }

    private IAsyncRelayCommand Command(Func<Task> operation, Func<bool> enabled) =>
        new AsyncRelayCommand(() => ExecuteAsync(operation, busy: true), () => IsConnected && !IsBusy && enabled());

    // Shared host discovery populates the picker. Only a local join or open adds a project to this window.
    private readonly ObservableCollection<SessionInfo> availableProjects = [];
    internal ObservableCollection<SessionInfo> AvailableProjects => IsSharedHost ? availableProjects : Sessions;
    public ObservableCollection<SessionInfo> Sessions { get; } = [];
    private Guid? snapshotInstance;
    public ObservableCollection<RecentInput> RecentInputs { get; } = [];
    public ObservableCollection<ProcedureInfo> Procedures { get; } = [];
    public ObservableCollection<OutputInfo> Outputs { get; } = [];
    public ObservableCollection<MemoryRegionInfo> MemoryRegions { get; } = [];
    public ObservableCollection<SearchHit> SearchHits { get; } = [];
    public ObservableCollection<CallGraphNode> CallGraphNodes { get; } = [];
    public ObservableCollection<CallGraphEdge> CallGraphEdges { get; } = [];
    public ObservableCollection<ResourceInfo> Resources { get; } = [];
    public ObservableCollection<DiagnosticInfo> Diagnostics { get; } = [];
    public ObservableCollection<ProjectNode> ProjectNodes { get; } = [];
    public ObservableCollection<ProcedureInfo> FilteredProcedures { get; } = [];
    public SourceDocument[] OpenDocuments => factory.OpenDocuments;
    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand<RecentInput> OpenRecentCommand { get; }
    public IAsyncRelayCommand OpenRawCommand { get; }
    public IAsyncRelayCommand SaveProjectCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand DecompileCommand { get; }
    public IAsyncRelayCommand ScanCommand { get; }
    public IAsyncRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand NavigateProcedureCommand { get; }
    public IAsyncRelayCommand OpenProcedureCommand { get; }
    public IAsyncRelayCommand RenameCommand { get; }
    public IAsyncRelayCommand MoreProceduresCommand { get; }
    public IAsyncRelayCommand OpenOutputCommand { get; }
    public IAsyncRelayCommand MemoryMapCommand { get; }
    public IAsyncRelayCommand MemoryCommand { get; }
    public IAsyncRelayCommand DisassemblyCommand { get; }
    public IAsyncRelayCommand EditSignatureCommand { get; }
    public IAsyncRelayCommand SetAnalysisOptionsCommand { get; }
    public IAsyncRelayCommand SearchMemoryCommand { get; }
    public IAsyncRelayCommand MoreSearchResultsCommand { get; }
    public IAsyncRelayCommand OpenSearchResultCommand { get; }
    public IAsyncRelayCommand NextSearchResultCommand { get; }
    public IAsyncRelayCommand PreviousSearchResultCommand { get; }
    public IAsyncRelayCommand LoadCallGraphCommand { get; }
    public IAsyncRelayCommand MoreCallGraphCommand { get; }
    public IAsyncRelayCommand OpenCallGraphProcedureCommand { get; }
    public IAsyncRelayCommand LoadResourcesCommand { get; }
    public IAsyncRelayCommand MoreResourcesCommand { get; }
    public IAsyncRelayCommand OpenResourceCommand { get; }
    public IAsyncRelayCommand NavigateDiagnosticCommand { get; }
    public IAsyncRelayCommand OpenProjectNodeCommand { get; }
    public IAsyncRelayCommand ProjectPropertiesCommand { get; }
    public IAsyncRelayCommand AddBinaryCommand { get; }
    public IAsyncRelayCommand AddMetadataCommand { get; }
    public IAsyncRelayCommand AddScriptCommand { get; }
    public IAsyncRelayCommand RemoveProjectInputCommand { get; }
    public IAsyncRelayCommand OpenImportsCommand { get; }
    public IRelayCommand<string> ShowToolCommand { get; }
    public IRelayCommand ShowSearchCommand { get; }
    public IRelayCommand CollapseProjectCommand { get; }
    public IRelayCommand ResetLayoutCommand { get; }
    public IRelayCommand CloseAllDocumentsCommand { get; }
    public IRootDock Layout { get => layout; private set => SetProperty(ref layout, value); }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string Activity { get => activity; private set => SetProperty(ref activity, value); }
    public string Address { get => address; set { SetProperty(ref address, value); NotifyCommands(); } }
    public string RenameText { get => renameText; set { SetProperty(ref renameText, value); NotifyCommands(); } }
    public string SignatureText { get => signatureText; set { SetProperty(ref signatureText, value); NotifyCommands(); } }
    public string SearchQuery
    {
        get => searchQuery;
        set
        {
            if (!SetProperty(ref searchQuery, value)) return;
            ++searchGeneration;
            searchOffset = null;
            searchSource = null;
            SelectedSearchHit = null;
            SearchHits.Clear();
            NotifyCommands();
        }
    }
    public string CallGraphText { get => callGraphText; private set => SetProperty(ref callGraphText, value); }
    public string ProcedureSummary { get => procedureSummary; private set => SetProperty(ref procedureSummary, value); }
    public bool ExtractResources { get => extractResources; set { SetProperty(ref extractResources, value); NotifyCommands(); } }
    public bool IsConnected { get => connected; private set { SetProperty(ref connected, value); NotifyCommands(); } }
    public bool IsBusy { get => isBusy; private set { SetProperty(ref isBusy, value); NotifyCommands(); } }
    public bool CanEditAnalysisOptions => SelectedSession?.JobId is null && IsConnected && !IsBusy;
    public string ProcedureFilter
    {
        get => procedureFilter;
        set
        {
            if (!SetProperty(ref procedureFilter, value)) return;
            procedureFilterDelay?.Cancel();
            ++procedureQueryGeneration;
            procedureOffset = null;
            Procedures.Clear();
            FilteredProcedures.Clear();
            ProcedureSummary = proceduresReady ? "Searching procedures..." : "No procedures loaded.";
            NotifyCommands();
            if (proceduresReady && SelectedSession is { } session)
                _ = RefreshProcedureFilterAsync(session);
        }
    }
    public ProjectNode? SelectedProjectNode
    {
        get => selectedProjectNode;
        set
        {
            SetProperty(ref selectedProjectNode, value);
            if (value is not null && !IsBusy)
            {
                var previousProgram = SelectedProgram?.Id;
                SelectedSession = Sessions.FirstOrDefault(session => session.Id == value.SessionId);
                if (value.ProgramId is { } programId)
                    SelectedProgram = SelectedSession?.Programs.FirstOrDefault(program => program.Id == programId);
                if (value.Item is MemoryRegionInfo region) SelectedRegion = region;
                if (value.Item is ResourceInfo resource) SelectedResource = resource;
                if (value.Item is OutputInfo output) SelectedOutput = output;
                if (value.Item is ProcedureInfo procedure) SelectedProcedure = procedure;
                if (previousProgram != SelectedProgram?.Id && SelectedSession is { } session)
                    _ = ExecuteAsync(() => LoadResultsAsync(session));
            }
            NotifyCommands();
        }
    }

    private async Task RefreshProcedureFilterAsync(SessionInfo session)
    {
        var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
        procedureFilterDelay = delay;
        var generation = procedureQueryGeneration;
        var filter = ProcedureFilter;
        try
        {
            await Task.Delay(250, delay.Token);
            var page = await client.GetProceduresAsync(
                ProcedurePageRequest(session, 0, filter), delay.Token);
            if (!IsCurrentProcedureQuery(session, generation)) return;
            SetProcedurePage(page, append: false);
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrentProcedureQuery(session, generation))
            {
                ProcedureSummary = "Procedure search failed.";
                Report(exception);
            }
        }
        finally
        {
            if (ReferenceEquals(procedureFilterDelay, delay)) procedureFilterDelay = null;
            delay.Dispose();
        }
    }

    private bool IsCurrentProcedureQuery(SessionInfo session, int generation) =>
        !token.IsCancellationRequested && generation == procedureQueryGeneration
        && SelectedSession?.Id == session.Id && SelectedSession.Revision == session.Revision;

    private void SetProcedurePage(ProcedurePage page, bool append)
    {
        var selectedId = SelectedProcedure?.Id;
        if (!append)
        {
            Procedures.Clear();
            FilteredProcedures.Clear();
        }
        foreach (var procedure in page.Items)
        {
            Procedures.Add(procedure);
            FilteredProcedures.Add(procedure);
        }
        procedureOffset = page.NextOffset;
        ProcedureSummary = $"{Procedures.Count:N0} / {page.Total:N0} procedures";
        if (!append) SelectedProcedure = Procedures.FirstOrDefault(procedure => procedure.Id == selectedId);
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanEditAnalysisOptions));
        foreach (var command in new[] { OpenCommand, OpenRawCommand, RefreshCommand, DecompileCommand, ScanCommand, CancelCommand,
            NavigateProcedureCommand, OpenProcedureCommand, RenameCommand, MoreProceduresCommand, OpenOutputCommand, MemoryMapCommand, MemoryCommand, DisassemblyCommand })
            command?.NotifyCanExecuteChanged();
        foreach (var command in new[] { EditSignatureCommand, SetAnalysisOptionsCommand, SearchMemoryCommand,
            MoreSearchResultsCommand, LoadCallGraphCommand, MoreCallGraphCommand, OpenCallGraphProcedureCommand,
            LoadResourcesCommand, MoreResourcesCommand, OpenResourceCommand, NavigateDiagnosticCommand,
            FilterDiagnosticsCommand, DiagnosticStackCommand, CopyDiagnosticsCommand,
            OpenSearchResultCommand, NextSearchResultCommand, PreviousSearchResultCommand })
            command?.NotifyCanExecuteChanged();
        OpenProjectNodeCommand?.NotifyCanExecuteChanged();
        ProjectPropertiesCommand?.NotifyCanExecuteChanged();
        AddBinaryCommand?.NotifyCanExecuteChanged();
        AddMetadataCommand?.NotifyCanExecuteChanged();
        AddScriptCommand?.NotifyCanExecuteChanged();
        RemoveProjectInputCommand?.NotifyCanExecuteChanged();
        OpenImportsCommand?.NotifyCanExecuteChanged();
        SaveProjectCommand?.NotifyCanExecuteChanged();
        OpenRecentCommand?.NotifyCanExecuteChanged();
        NotifyWorkspaceCommands();
        NotifyCodeCommands();
        NotifySearchCommands();
        foreach (var document in factory.OpenDocuments)
        {
            document.LoadMoreCommand?.NotifyCanExecuteChanged();
            if (document is MemoryDocument memory)
            {
                memory.GoCommand?.NotifyCanExecuteChanged();
                memory.BackCommand?.NotifyCanExecuteChanged();
                memory.ForwardCommand?.NotifyCanExecuteChanged();
                memory.NextPageCommand?.NotifyCanExecuteChanged();
                memory.NavigateRegionCommand?.NotifyCanExecuteChanged();
                foreach (var command in memory.SelectionCommands) command?.NotifyCanExecuteChanged();
            }
        }
    }

    public SessionInfo? SelectedSession
    {
        get => selectedSession;
        set
        {
            var previousSessionId = selectedSession?.Id;
            if (!SetProperty(ref selectedSession, value))
                return;
            procedureFilterDelay?.Cancel();
            ++procedureQueryGeneration;
            proceduresReady = false;
            SelectedProgram = value?.Programs.FirstOrDefault();
            SelectedProcedure = null;
            SelectedOutput = null;
            SelectedResource = null;
            ExtractResources = value?.AnalysisOptions?.ExtractResources ?? false;
            Procedures.Clear();
            FilteredProcedures.Clear();
            ProcedureSummary = "No procedures loaded.";
            Outputs.Clear();
            if (value is null || value.Id != previousSessionId) ClearDiagnostics();
            MemoryRegions.Clear();
            SearchHits.Clear();
            CallGraphNodes.Clear();
            Resources.Clear();
            CallGraphText = "";
            procedureOffset = null;
            searchOffset = null;
            callGraphOffset = null;
            resourceOffset = null;
            NotifyCommands();
            if (!IsBusy && value is not null)
                _ = ExecuteAsync(() => LoadResultsAsync(value));
        }
    }
    public ProgramInfo? SelectedProgram
    {
        get => selectedProgram;
        set
        {
            if (!SetProperty(ref selectedProgram, value))
                return;
            ClearProgramViews();
            if (SelectedProcedure?.ProgramId != value?.Id)
                SelectedProcedure = null;
            NotifyCommands();
        }
    }
    public ProcedureInfo? SelectedProcedure
    {
        get => selectedProcedure;
        set
        {
            SetProperty(ref selectedProcedure, value);
            RenameText = value?.Name ?? "";
            SignatureText = value?.Signature ?? "";
            if (value is not null)
            {
                SelectedProgram = SelectedSession?.Programs.FirstOrDefault(program => program.Id == value.ProgramId);
                Address = value.Address;
            }
            NotifyCommands();
        }
    }
    public OutputInfo? SelectedOutput { get => selectedOutput; set { SetProperty(ref selectedOutput, value); NotifyCommands(); } }
    public MemoryRegionInfo? SelectedRegion
    {
        get => selectedRegion;
        set { SetProperty(ref selectedRegion, value); if (value is not null) Address = value.Address; }
    }
    public SearchHit? SelectedSearchHit
    {
        get => selectedSearchHit;
        set
        {
            SetProperty(ref selectedSearchHit, value);
            if (value is not null) Address = value.Address;
            NotifyCommands();
        }
    }
    public CallGraphNode? SelectedCallGraphNode
    {
        get => selectedCallGraphNode;
        set
        {
            SetProperty(ref selectedCallGraphNode, value);
            if (value is not null)
            {
                var procedure = Procedures.FirstOrDefault(item => item.Id == value.ProcedureId);
                SelectedProcedure = procedure ?? new(value.ProcedureId, SelectedProgram?.Id ?? Guid.Empty, value.Name, value.Address);
            }
            NotifyCommands();
        }
    }
    public ResourceInfo? SelectedResource { get => selectedResource; set { SetProperty(ref selectedResource, value); NotifyCommands(); } }
    public DiagnosticInfo? SelectedDiagnostic { get => selectedDiagnostic; set { SetProperty(ref selectedDiagnostic, value); NotifyCommands(); } }

    public Task ConnectAsync() => ExecuteAsync(async () =>
    {
        var state = await client.GetStateAsync(token);
        IsConnected = true;
        await ApplyStateAsync(state);
        Status = IsSharedHost ? "Connected. Choose a project or open a file."
            : "Connected to the Reko host.";
        if (!IsSharedHost) await RestoreSavedLayoutAsync();
        watching ??= WatchAsync(state);
    });

    private async Task WatchAsync(StateSnapshot initial)
    {
        try
        {
            await foreach (var update in client.WatchStateAsync(token, initial))
            {
                if (update.ConnectionError is { } error)
                {
                    IsConnected = false;
                    Status = $"Disconnected; reconnecting: {error}";
                    AppendActivity(Status);
                    continue;
                }
                if (update.Snapshot is not { } state)
                    continue;
                var reconnected = !IsConnected;
                IsConnected = true;
                if (reconnected)
                    Status = "Reconnected and resynchronized.";
                if (IsBusy)
                    deferred = state;
                else
                    await ExecuteAsync(() => ApplyStateAsync(state));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { Report(exception); }
    }

    private async Task ApplyStateAsync(StateSnapshot state)
    {
        var hostChanged = snapshotInstance.HasValue && snapshotInstance != state.InstanceId;
        snapshotInstance = state.InstanceId;
        var previous = SelectedSession;
        var selectedId = previous?.Id;
        runningSessions = state.Sessions.Where(s => s.Job?.State is JobState.Queued or JobState.Running)
            .Select(s => s.Session.Id).ToHashSet();
        var items = state.Sessions.Select(snapshot => snapshot.Session).ToArray();
        if (IsSharedHost)
        {
            for (int i = availableProjects.Count - 1; i >= 0; --i)
                if (!items.Any(item => item.Id == availableProjects[i].Id))
                    availableProjects.RemoveAt(i);
            foreach (var item in items)
                UpdateSession(availableProjects, item, hostChanged);
            var opened = Sessions.Select(s => s.Id).ToHashSet();
            items = items.Where(s => opened.Contains(s.Id)).ToArray();
        }
        foreach (var old in Sessions)
        {
            var updated = items.FirstOrDefault(item => item.Id == old.Id);
            if (updated is not null && old.Programs.Any(program => !updated.Programs.Any(item => item.Id == program.Id)))
                foreach (var document in factory.OpenDocuments.Where(document => document.SessionId == old.Id && document.CanClose))
                    factory.CloseDockable(document);
        }
        for (var i = Sessions.Count - 1; i >= 0; --i)
            if (!items.Any(item => item.Id == Sessions[i].Id))
            {
                foreach (var document in factory.OpenDocuments.Where(document => document.SessionId == Sessions[i].Id && document.CanClose))
                    factory.CloseDockable(document);
                Sessions.RemoveAt(i);
            }
        foreach (var item in items)
            UpdateSession(Sessions, item, hostChanged);
        SynchronizeProjectTree();
        var selection = Sessions.FirstOrDefault(item => item.Id == selectedId) ?? Sessions.FirstOrDefault();
        var refreshResults = selection is not null
            && (hostChanged || previous?.Id != selection.Id || previous.Revision != selection.Revision);
        if (previous?.Id != selection?.Id)
        {
            procedureFilterDelay?.Cancel();
            ++procedureQueryGeneration;
            proceduresReady = false;
            Procedures.Clear();
            FilteredProcedures.Clear();
            ProcedureSummary = "No procedures loaded.";
            procedureOffset = null;
        }
        if (selection is null && previous is not null)
        {
            SelectedProjectNode = null;
            SelectedSession = null;
        }
        selectedSession = selection;
        OnPropertyChanged(nameof(SelectedSession));
        ExtractResources = selection?.AnalysisOptions?.ExtractResources ?? false;
        SelectedProgram = selection?.Programs.FirstOrDefault(program => program.Id == selectedProgram?.Id)
            ?? selection?.Programs.FirstOrDefault();
        NotifyCommands();
        if (selection is not null && refreshResults)
        {
            ClearProgramViews(keepHierarchy: selection.AnalysisStage >= AnalysisStage.Scanned);
            await LoadResultsAsync(selection);
        }
        foreach (var document in factory.OpenDocuments)
        {
            var updated = items.FirstOrDefault(item => item.Id == document.SessionId);
            if (updated is not null && updated.Revision != document.Revision
                && (state.Sessions.First(item => item.Session.Id == updated.Id).Job?.State == JobState.Completed
                    || document is TextFileDocument && !runningSessions.Contains(updated.Id)
                    || updated.JobId is null && document.Descriptor?.Kind is "memory" or "disassembly")
                && document.Reload is { } reload)
                await reload(updated);
        }
    }

    private static void UpdateSession(ObservableCollection<SessionInfo> list, SessionInfo item, bool force = false)
    {
        for (int i = 0; i < list.Count; ++i)
        {
            if (list[i].Id != item.Id) continue;
            if (force || list[i].Revision != item.Revision) list[i] = item;
            return;
        }
        list.Add(item);
    }

    public bool IsSharedHost => client.SharedInstanceId.HasValue;

    internal async Task<bool> ConfirmShutdownAsync()
    {
        if (client.SharedInstanceId is not { } id || !IsConnected || IsBusy) return false;
        if (await Dialogs.ConfirmAsync("Stop Reko host?",
            "This disconnects all clients and interrupts running jobs. Saved projects and session data are retained. Stop the host and exit?") != ConfirmResult.Yes)
            return false;
        try { return await client.ShutdownAsync(id, token); }
        catch (Exception ex) { Report(ex); return false; }
    }

    internal Task JoinProjectAsync(Guid id) => ExecuteAsync(async () =>
    {
        await ApplyStateAsync(await client.GetStateAsync(token));
        var session = AvailableProjects.FirstOrDefault(s => s.Id == id)
            ?? throw new InvalidOperationException("The selected project was closed by another client.");
        await ActivateProjectAsync(session);
        if (session.ProjectPath is { } project) RememberRecent(new(project));
        Status = $"Opened {session.ProjectPath ?? session.InputPath}";
    }, busy: true);

    internal event Action? ProjectActivated;

    private async Task ActivateProjectAsync(SessionInfo session)
    {
        UpdateSession(Sessions, session);
        SynchronizeProjectTree();
        SelectedSession = session;
        if (IsSharedHost)
        {
            SelectedProjectNode = ProjectNodes.First(node => node.SessionId == session.Id);
            SelectedProjectNode.IsExpanded = true;
            Status = $"Loading {Path.GetFileName(session.ProjectPath ?? session.InputPath)}…";
            ProjectActivated?.Invoke();
        }
        await LoadResultsAsync(session);
        if (IsSharedHost) await RestoreSavedLayoutAsync();
    }

    private async Task OpenAsync()
    {
        var path = await chooseBinary();
        if (path is null) return;
        await OpenInputAsync(new(path));
    }

    private async Task OpenRawAsync()
    {
        var path = await chooseBinary();
        if (path is null) return;
        var options = await (chooseRawOptions ?? throw new InvalidOperationException("No raw-image dialog is configured."))(
            await client.GetFormatsAsync(token));
        if (options is null) return;
        await OpenInputAsync(new(path, options));
    }

    public Task OpenDroppedFileAsync(string path) => ExecuteAsync(() => OpenInputAsync(new(path)), busy: true);

    private async Task OpenInputAsync(RecentInput input)
    {
        string? destination = null;
        var isProject = input.Raw is null && input.Assembler is null &&
            Path.GetExtension(input.Path).Equals(".dcproject", StringComparison.OrdinalIgnoreCase);
        if (!isProject && chooseProjectPath is not null)
        {
            destination = await chooseProjectPath(Path.ChangeExtension(Path.GetFileName(input.Path), ".dcproject"));
            if (destination is null) return;
        }
        SessionInfo session;
        while (true)
        {
            var result = await client.OpenOrBrowseAsync(new(input.Path, input.Raw, input.Assembler,
                input.AssemblerLoadAddress, input.Fragments, destination, ReuseProject: true), token);
            if (result.Session is { } opened)
            {
                session = opened;
                break;
            }
            var fragment = await Dialogs.SelectArchiveMemberAsync(input.Fragments?.LastOrDefault() ?? Path.GetFileName(input.Path),
                result.Entries ?? throw new InvalidDataException("Missing archive listing."));
            if (fragment is null) return;
            input = input with { Fragments = [.. input.Fragments ?? [], fragment] };
        }
        if (IsSharedHost) UpdateSession(availableProjects, session);
        await ActivateProjectAsync(session);
        Status = $"Loaded {session.Programs.Count} program(s): {Path.GetFileName(input.Path)}";
        AppendActivity(Status);
        RememberRecent(new(session.ProjectPath ?? input.Path));
    }

    private readonly HashSet<Guid> hiddenStartProjects;
    internal bool IsHiddenOnStart(Guid id) => hiddenStartProjects.Contains(id);

    internal void RemoveFromStart(RecentInput input, Guid? sessionId)
    {
        preferences?.RemoveFromStart(input, sessionId);
        if (sessionId is { } id) hiddenStartProjects.Add(id);
        if (preferences is not null) ReloadRecentInputs(preferences);
        else RecentInputs.Remove(input);
    }

    private void RememberRecent(RecentInput input)
    {
        if (SelectedSession is { } session) hiddenStartProjects.Remove(session.Id);
        if (preferences is null) return;
        preferences.Remember(input, SelectedSession?.Id);
        ReloadRecentInputs(preferences);
    }

    private void ReloadRecentInputs(WorkspacePreferences preferences)
    {
        RecentInputs.Clear();
        foreach (var item in preferences.Data.RecentInputs) RecentInputs.Add(item);
    }

    private Task ScanAsync() => RunAnalysisAsync(scanOnly: true);

    private Task DecompileAsync() => RunAnalysisAsync(scanOnly: false);

    private async Task RunAnalysisAsync(bool scanOnly = false, bool nextPhase = false)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        session = await client.GetSessionAsync(session.Id, token);
        var job = nextPhase ? await client.NextPhaseAsync(session.Id, token)
            : scanOnly ? await client.ScanAsync(session.Id, token)
            : await client.DecompileAsync(session.Id, token);
        activeJob = job.Id;
        NotifyCommands();
        try
        {
            while (job.State is JobState.Queued or JobState.Running)
            {
                Status = job.Stage;
                ShowDiagnostics(job);
                await Task.Delay(250, token);
                job = await client.GetJobAsync(job.Id, token);
            }
            ShowDiagnostics(job);
            if (job.State == JobState.Failed)
            {
                ReplaceSelected(await client.GetSessionAsync(session.Id, token));
                throw new InvalidOperationException(job.Error ?? "Analysis failed.");
            }
            if (job.State == JobState.Cancelled) { Status = "Cancelled"; return; }
            session = await client.GetSessionAsync(session.Id, token);
            ReplaceSelected(session);
            await LoadResultsAsync(session);
            if (SelectedOutput is not null)
                await OpenOutputAsync();
            Status = session.AnalysisStage switch
            {
                AnalysisStage.Scanned => $"Scanned - {Procedures.Count} procedures loaded; analyze data flow or finish decompilation",
                AnalysisStage.Analyzed => $"Analyzed - data flow of {Procedures.Count} procedures; reconstruct data types to finish",
                _ => $"Completed - {Procedures.Count} procedures loaded, {Outputs.Count} documents"
            };
            AppendActivity(Status);
        }
        finally { activeJob = null; NotifyCommands(); }
    }

    private void ReplaceSelected(SessionInfo session)
    {
        var procedure = SelectedProcedure;
        var index = Sessions.ToList().FindIndex(item => item.Id == session.Id);
        if (index >= 0) Sessions[index] = session;
        selectedSession = session;
        OnPropertyChanged(nameof(SelectedSession));
        ExtractResources = session.AnalysisOptions?.ExtractResources ?? ExtractResources;
        SelectedProgram ??= session.Programs.FirstOrDefault();
        SelectedProcedure = procedure;
    }

    private async Task LoadResultsAsync(SessionInfo session)
    {
        if (SelectedSession?.Id != session.Id) return;
        if (session.JobId is not { } jobId)
        {
            var report = await client.GetDiagnosticsAsync(new(session.Id), token);
            if (SelectedSession?.Id != session.Id) return;
            ShowDiagnostics(report);
            if (SelectedProgram is { } loaded) await LoadProjectProgramAsync(session, loaded);
            return;
        }
        var job = await client.GetJobAsync(jobId, token);
        if (SelectedSession?.Id != session.Id) return;
        ShowDiagnostics(job);
        if (job.State != JobState.Completed && session.AnalysisStage < AnalysisStage.Scanned)
        {
            if (job.State is JobState.Failed or JobState.Cancelled && SelectedProgram is { } program)
                await LoadProjectProgramAsync(session, program);
            return;
        }
        proceduresReady = true;
        procedureFilterDelay?.Cancel();
        var generation = ++procedureQueryGeneration;
        var page = await client.GetProceduresAsync(
            ProcedurePageRequest(session, 0, ProcedureFilter), token);
        var outputs = session.AnalysisStage == AnalysisStage.Completed
            ? await client.ListOutputsAsync(session.Id, token)
            : [];
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision) return;
        if (IsCurrentProcedureQuery(session, generation)) SetProcedurePage(page, append: false);
        Outputs.Clear();
        foreach (var output in outputs) Outputs.Add(output);
        SelectedOutput = Outputs.FirstOrDefault(output => output.Name.EndsWith(".c", StringComparison.Ordinal)) ?? Outputs.FirstOrDefault();
        NotifyCommands();
        if (SelectedProgram is { } selected)
            await LoadProjectProgramAsync(session, selected);
        UpdateOutputNodes(session, outputs);
        await RefreshHierarchyAsync();
        foreach (var document in factory.OpenDocuments)
            if (document.SessionId == session.Id && document.Revision != session.Revision && document.Reload is { } reload)
                await reload(session);
    }

    private async Task MoreProceduresAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var offset = procedureOffset ?? throw new InvalidOperationException("There are no more procedures.");
        var generation = procedureQueryGeneration;
        var page = await client.GetProceduresAsync(
            ProcedurePageRequest(session, offset, ProcedureFilter), token);
        if (IsCurrentProcedureQuery(session, generation)) SetProcedurePage(page, append: true);
    }

    private async Task OpenOutputAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var output = SelectedOutput ?? throw new InvalidOperationException("Select an output.");
        await LoadSourceAsync(session, output.Id, output.Name, procedure: false);
    }

    private async Task OpenProcedureAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        await OpenCodeAsync(session, procedure);
    }

    private Task NavigateProcedureAsync() => OpenProcedureAsync();

    private async Task LoadSourceAsync(SessionInfo session, Guid id, string title, bool procedure, bool activate = true)
    {
        async Task<OutputChunk> Read(int offset)
        {
            if (!procedure)
                return await client.CallAsync<OutputChunk>("outputs.read", new OutputRequest(session.Id, id, offset, ExpectedRevision: session.Revision), token);
            var detail = await client.GetProcedureAsync(new(session.Id, id, offset, ExpectedRevision: session.Revision), token);
            title = detail.Procedure.Name + ".c";
            return detail.Source;
        }
        var chunk = await Read(0);
        var document = factory.AddSource(id.ToString(), title, chunk.Text, activate);
        document.Colorize = Path.GetExtension(title) is ".c" or ".h" or ".inc";
        document.Descriptor = new(procedure ? "procedure" : "output", session.Id, Argument: id.ToString(), Name: title);
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.HasMore = chunk.NextOffset is not null;
        document.Reload = updated => LoadSourceAsync(updated, id, title, procedure, activate: false);
        document.LoadMoreCommand = new AsyncRelayCommand(() => ExecuteAsync(async () =>
        {
            var next = chunk.NextOffset ?? throw new InvalidOperationException("There is no next page.");
            chunk = await Read(next);
            if (document.Revision != chunk.Revision)
                throw new HostException("StaleRevision", "This document changed while its page was loading. The new revision has been refreshed.");
            document.Text += chunk.Text;
            document.HasMore = chunk.NextOffset is not null;
        }), () => document.HasMore && IsConnected);
    }

    private async Task RenameAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        var updated = await client.RenameProcedureAsync(new(session.Id, procedure.Id, RenameText, session.Revision), token);
        ReplaceSelected(updated);
        await LoadResultsAsync(updated);
        Status = $"Renamed procedure; revision {updated.Revision}";
    }

    private async Task MemoryMapAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var regions = await client.GetMemoryMapAsync(session.Id, program.Id, token);
        MemoryRegions.Clear();
        foreach (var region in regions) MemoryRegions.Add(region);
        SelectedRegion = MemoryRegions.FirstOrDefault();
        factory.ShowTool("Memory");
    }

    private void SynchronizeProjectTree()
    {
        foreach (var node in ProjectNodes.Where(node => !Sessions.Any(session => session.Id == node.SessionId)).ToArray())
            ProjectNodes.Remove(node);
        foreach (var session in Sessions)
        {
            var root = ProjectNodes.FirstOrDefault(node => node.SessionId == session.Id);
            if (root is null)
            {
                root = new ProjectNode
                {
                    Title = Path.GetFileName(session.ProjectPath ?? session.InputPath), Kind = "Project",
                    SessionId = session.Id, IsExpanded = true
                };
                ProjectNodes.Add(root);
            }
            root.Title = Path.GetFileName(session.ProjectPath ?? session.InputPath);
            foreach (var node in root.Children.Where(node => node.Kind == "Program"
                && !session.Programs.Any(program => program.Id == node.ProgramId)).ToArray())
                root.Children.Remove(node);
            foreach (var program in session.Programs)
            {
                if (root.Children.Any(node => node.ProgramId == program.Id)) continue;
                root.Children.Add(new ProjectNode
                {
                    Title = $"{program.Name} ({program.Architecture})", Kind = "Program",
                    SessionId = session.Id, ProgramId = program.Id, IsExpanded = true
                });
            }
        }
    }

    private ProjectNode ProgramNode(SessionInfo session, ProgramInfo program) =>
        ProjectNodes.First(node => node.SessionId == session.Id).Children.First(node => node.ProgramId == program.Id);

    private async Task LoadProjectProgramAsync(SessionInfo session, ProgramInfo program)
    {
        ProjectDetails details;
        LibraryCatalog libraries;
        ProgramProperties properties;
        SegmentInfo[] segments;
        ResourcePage resources;
        try
        {
            details = await client.GetProjectDetailsAsync(session.Id, token);
            libraries = await client.GetLibrariesAsync(session.Id, token);
            properties = await client.GetProgramPropertiesAsync(new(session.Id, program.Id), token);
            segments = await client.GetSegmentsAsync(new(session.Id, program.Id, DeferAnalysis: true), token);
            resources = await client.GetResourcesAsync(new(session.Id, program.Id, ExpectedRevision: session.Revision), token);
        }
        catch (HostException exception) when (exception.Code == "StaleRevision")
        {
            // Another client changed the project; the change notification reloads the newer revision.
            return;
        }
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision
            || SelectedProgram?.Id != program.Id) return;
        SynchronizeProjectTree();
        var root = ProjectNodes.First(item => item.SessionId == session.Id);
        var expandedFileGroups = root.Children.Where(item => item.IsExpanded).Select(item => item.Kind).ToHashSet();
        foreach (var group in root.Children.Where(item => item.Kind is "MetadataFiles" or "ScriptFiles").ToArray())
            root.Children.Remove(group);
        void AddFiles(string kind, string title, IReadOnlyList<string> paths)
        {
            var group = new ProjectNode { Title = title, Kind = kind, SessionId = session.Id, IsExpanded = expandedFileGroups.Contains(kind) };
            foreach (var path in paths)
                group.Children.Add(new ProjectNode
                {
                    Title = Path.GetFileName(path), Kind = kind == "MetadataFiles" ? "MetadataFile" : "ScriptFile",
                    SessionId = session.Id, Item = path, ToolTip = path
                });
            root.Children.Add(group);
        }
        AddFiles("MetadataFiles", "Metadata files", details.MetadataFiles
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is not (".sig" or ".pat")).ToArray());
        ShowLibraries(root, libraries);
        AddFiles("ScriptFiles", "Scripts", details.ScriptFiles);
        var node = ProgramNode(session, program);
        var expanded = node.Children.SelectMany(Descendants).Where(item => item.IsExpanded)
            .Select(item => (item.Kind, item.Title)).ToHashSet();
        node.Children.Clear();
        ProjectNode Category(string title, string kind, object? item = null, string? toolTip = null)
        {
            var category = new ProjectNode
            {
                Title = title, Kind = kind, SessionId = session.Id, ProgramId = program.Id, Item = item, ToolTip = toolTip,
                IsExpanded = expanded.Contains((kind, title)) || kind == "Segments"
            };
            node.Children.Add(category);
            return category;
        }
        var input = details.Programs.First(item => item.Id == program.Id);
        var architectureHint = input.AssemblerArchitecture is null ? properties.Architecture
            : $"Assembler: {input.AssemblerArchitecture} at {input.AssemblerLoadAddress}\n{input.Path}";
        Category($"Architecture: {properties.ArchitectureDescription}", "Architecture", properties, architectureHint);
        Category($"Platform: {properties.PlatformDescription}", "Platform", properties, properties.Platform);
        var segmentRoot = Category("Segments", "Segments");
        MemoryRegions.Clear();
        // Share the first exact lookup across all expanded nodes of this tree.
        Task<SegmentInfo[]>? exactSegments = null;
        foreach (var segment in segments)
        {
            var region = segment.Region;
            MemoryRegions.Add(region);
            var segmentNode = new ProjectNode
            {
                Title = $"{region.Name}  {region.Address}  ({region.Length:N0} bytes)",
                Kind = "Segment", SessionId = session.Id, ProgramId = program.Id, Item = region,
                ToolTip = $"{region.Name}\nAddress: {region.Address}\nSize: {region.Length:X}\n{region.Access}"
            };
            if (segment.GlobalsDeferred || segment.ProcedureCount + segment.GlobalCount > 0)
            {
                segmentNode.Children.Add(new ProjectNode { Title = "Loading...", Kind = "Placeholder", SessionId = session.Id });
                Task LoadChildren(ProjectNode item) => ExecuteAsync(async () =>
                {
                    var current = segment;
                    if (segment.GlobalsDeferred)
                    {
                        var pending = exactSegments ??= client.GetSegmentsAsync(new(session.Id, program.Id), token);
                        SegmentInfo[] resolved;
                        try { resolved = await pending; }
                        catch
                        {
                            if (exactSegments == pending) exactSegments = null;
                            item.LoadChildren = LoadChildren;
                            throw;
                        }
                        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision ||
                            SelectedProgram?.Id != program.Id) return;
                        current = resolved.First(s => s.Region.Address == region.Address);
                    }
                    await LoadSegmentChildrenAsync(item, session, program, current);
                });
                segmentNode.LoadChildren = LoadChildren;
            }
            segmentRoot.Children.Add(segmentNode);
            if (expanded.Contains(("Segment", segmentNode.Title))) segmentNode.IsExpanded = true;
        }
        if (string.IsNullOrWhiteSpace(Address)) Address = segments.FirstOrDefault()?.Region.Address ?? "";
        var resourceRoot = Category("Resources", "Resources");
        AppendResourceNodes(resourceRoot, resources, session.Id, program.Id, expanded);
        Category("Imports", "Imports");
        Category("Call graph", "CallGraph");
        Category("Output documents", "Outputs");
        Resources.Clear();
        foreach (var resource in resources.Items) Resources.Add(resource);
        resourceOffset = resources.NextOffset;
        NotifyCommands();
    }

    private async Task LoadSegmentChildrenAsync(ProjectNode node, SessionInfo session, ProgramInfo program, SegmentInfo segment)
    {
        node.Children.Clear();
        if (segment.GlobalCount > 0)
            node.Children.Add(new ProjectNode
            {
                Title = "Global variables", Kind = "Globals", SessionId = session.Id, ProgramId = program.Id, Item = segment.Region
            });
        if (segment.ProcedureCount > 0)
            await AppendSegmentProceduresAsync(node, session, program, segment.Region.Address, 0);
    }

    private sealed record SegmentPage(string Address, int Offset);

    private async Task AppendSegmentProceduresAsync(ProjectNode node, SessionInfo session, ProgramInfo program, string address, int offset)
    {
        if (offset == 0 && Sessions.FirstOrDefault(item => item.Id == session.Id)?.AnalysisStage == AnalysisStage.Initial) return;
        var page = await client.GetSegmentProceduresAsync(new(session.Id, program.Id, address, offset, ExpectedRevision: session.Revision), token);
        foreach (var procedure in page.Items)
            node.Children.Add(new ProjectNode
            {
                Title = procedure.Name, Kind = "Procedure", SessionId = session.Id, ProgramId = program.Id,
                Item = procedure, ToolTip = procedure.Address
            });
        if (page.NextOffset is { } next)
            node.Children.Add(new ProjectNode
            {
                Title = "Load more procedures...", Kind = "MoreProcedures", SessionId = session.Id,
                ProgramId = program.Id, Item = new SegmentPage(address, next)
            });
    }

    private static void AppendResourceNodes(ProjectNode resourceRoot, ResourcePage page, Guid sessionId, Guid programId,
        HashSet<(string Kind, string Title)>? expanded = null)
    {
        foreach (var resource in page.Items)
        {
            var parent = resourceRoot;
            var parts = resource.Path.Split('/');
            foreach (var part in parts[..^1])
            {
                var group = parent.Children.FirstOrDefault(item => item.Kind == "ResourceGroup" && item.Title == part);
                if (group is null)
                {
                    group = new ProjectNode
                    {
                        Title = part, Kind = "ResourceGroup", SessionId = sessionId, ProgramId = programId,
                        IsExpanded = expanded?.Contains(("ResourceGroup", part)) == true
                    };
                    parent.Children.Add(group);
                }
                parent = group;
            }
            parent.Children.Add(new ProjectNode
            {
                Title = $"{parts[^1]} ({resource.Length:N0} bytes)", Kind = "Resource",
                SessionId = sessionId, ProgramId = programId, Item = resource
            });
        }
        if (page.NextOffset is { } nextOffset)
            resourceRoot.Children.Add(new ProjectNode
            {
                Title = "Load more resources...", Kind = "MoreResources",
                SessionId = sessionId, ProgramId = programId, Item = nextOffset
            });
    }

    private static IEnumerable<ProjectNode> Descendants(ProjectNode node)
    {
        yield return node;
        foreach (var child in node.Children.SelectMany(Descendants)) yield return child;
    }

    private void UpdateOutputNodes(SessionInfo session, IReadOnlyList<OutputInfo> outputs)
    {
        foreach (var program in session.Programs)
        {
            var group = ProgramNode(session, program).Children.FirstOrDefault(node => node.Kind == "Outputs");
            if (group is null) continue;
            group.Children.Clear();
            foreach (var output in outputs.Where(output => output.ProgramId == program.Id))
                group.Children.Add(new ProjectNode
                {
                    Title = output.Name, Kind = "Output", SessionId = session.Id,
                    ProgramId = program.Id, Item = output
                });
        }
    }

    private async Task OpenProjectNodeAsync()
    {
        var node = SelectedProjectNode ?? throw new InvalidOperationException("Select a project item.");
        var session = Sessions.First(session => session.Id == node.SessionId);
        SelectedSession = session;
        SelectedProgram = session.Programs.FirstOrDefault(program => program.Id == node.ProgramId) ?? session.Programs.FirstOrDefault();
        switch (node.Kind)
        {
        case "Project":
        case "Program":
            node.IsExpanded = true;
            await LoadResultsAsync(session);
            break;
        case "Segment":
            SelectedRegion = (MemoryRegionInfo) (node.Item ?? throw new InvalidOperationException("Missing segment."));
            await MemoryAsync();
            break;
        case "Procedure":
            SelectedProcedure = (ProcedureInfo) (node.Item ?? throw new InvalidOperationException("Missing procedure."));
            await NavigateProcedureAsync();
            break;
        case "MoreProcedures":
            var page = (SegmentPage) (node.Item ?? throw new InvalidOperationException("Missing procedure page."));
            var parent = FindParent(node) ?? throw new InvalidOperationException("The procedure page is no longer in the project tree.");
            parent.Children.Remove(node);
            await AppendSegmentProceduresAsync(parent, session, SelectedProgram!, page.Address, page.Offset);
            break;
        case "Globals":
            var region = (MemoryRegionInfo) (node.Item ?? throw new InvalidOperationException("Missing segment."));
            await OpenGlobalsCodeAsync(session, SelectedProgram!, region.Address, region.Name);
            break;
        case "Platform":
            await EditProgramPropertiesAsync();
            break;
        case "Architecture":
            await ShowProjectPropertiesAsync();
            break;
        case "Resource":
            SelectedResource = (ResourceInfo) (node.Item ?? throw new InvalidOperationException("Missing resource."));
            await OpenResourceAsync();
            break;
        case "Resources":
            await LoadResourcesAsync();
            factory.ShowTool("Resources");
            break;
        case "MoreResources":
            var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
            var offset = node.Item is int value ? value : throw new InvalidOperationException("Missing resource page offset.");
            var root = ProgramNode(session, program).Children.First(item => item.Kind == "Resources");
            var resources = await client.GetResourcesAsync(new(session.Id, program.Id, offset, ExpectedRevision: session.Revision), token);
            if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision
                || SelectedProgram?.Id != program.Id || !root.Children.Contains(node)) return;
            root.Children.Remove(node);
            AppendResourceNodes(root, resources, session.Id, program.Id);
            break;
        case "Imports": await OpenImportsAsync(); break;
        case "CallGraph": await LoadCallGraphAsync(); break;
        case "SignatureFile":
            await ShowProjectPropertiesAsync();
            break;
        case "MetadataFile":
        case "ScriptFile":
            await OpenProjectFileAsync(session, (string) node.Item!);
            break;
        case "Output":
            SelectedOutput = (OutputInfo) (node.Item ?? throw new InvalidOperationException("Missing output."));
            await OpenOutputAsync();
            break;
        case "Placeholder": break;
        default: node.IsExpanded = !node.IsExpanded; break;
        }
    }

    private ProjectNode? FindParent(ProjectNode child) =>
        ProjectNodes.SelectMany(Descendants).FirstOrDefault(node => node.Children.Contains(child));

    private async Task ShowProjectPropertiesAsync()
    {
        var node = SelectedProjectNode ?? throw new InvalidOperationException("Select a project item.");
        if (node.Kind is "Program" or "Architecture" or "Platform" && dialogs is not null)
        {
            await EditProgramPropertiesAsync();
            return;
        }
        var session = Sessions.First(item => item.Id == node.SessionId);
        var details = await client.GetProjectDetailsAsync(session.Id, token);
        if (details.Revision != session.Revision)
            throw new HostException("StaleRevision", "The project changed. Refresh before viewing its properties.");
        var text = node.Kind switch
        {
            "Project" => $"Project\n\nInput: {details.InputPath}\nProject file: {session.ProjectPath ?? "(not saved)"}\nOutput folder: {session.OutputDirectory}\nPrograms: {details.Programs.Count}\nMetadata files: {details.MetadataFiles.Count}\nScripts: {details.ScriptFiles.Count}\nAnalysis: {session.AnalysisStage}\nRevision: {details.Revision}",
            "Program" => FormatProgram(details.Programs.First(item => item.Id == node.ProgramId)),
            "Architecture" or "Platform" when node.Item is ProgramProperties properties =>
                $"Program {properties.Name}\n\nArchitecture: {properties.ArchitectureDescription} ({properties.Architecture})\nPlatform: {properties.PlatformDescription} ({properties.Platform})\nOutput files: {properties.OutputFilePolicy ?? "default"}\nHeuristics: {(properties.Heuristics.Count == 0 ? "none" : string.Join(", ", properties.Heuristics))}",
            "Segment" when node.Item is MemoryRegionInfo region =>
                $"Segment\n\nName: {region.Name}\nAddress: {region.Address}\nLength: {region.Length:N0} bytes\nAccess: {region.Access}\nAddress unit: {region.UnitBits} bits",
            "Procedure" when node.Item is ProcedureInfo procedure =>
                $"Procedure\n\nName: {procedure.Name}\nAddress: {procedure.Address}\nSignature: {procedure.Signature ?? "(inferred)"}",
            "Resource" when node.Item is ResourceInfo resource =>
                $"Resource\n\nName: {resource.Name}\nPath: {resource.Path}\nType: {resource.Type}\nExtension: {resource.FileExtension}\nLength: {resource.Length:N0} bytes",
            "SignatureFile" or "SignatureDirectory" or "SignatureGlobal" or "SignatureLocal" => node.ToolTip ?? node.Title,
            "MetadataFile" or "ScriptFile" => $"{node.Kind}\n\nPath: {node.Item}",
            "Output" when node.Item is OutputInfo output => $"Output\n\nName: {output.Name}\nLength: {output.Length:N0} characters",
            _ => $"{node.Title}\n\nProject: {details.InputPath}"
        };
        var document = factory.AddSource($"properties-{node.SessionId:N}-{node.ProgramId}-{node.Kind}-{node.Title}",
            $"Properties: {node.Title}", text);
        document.SessionId = session.Id;
        document.Revision = details.Revision;
    }

    private static string FormatProgram(ProgramDetails program) =>
        $"Program\n\nName: {program.Name}\nPath: {program.Path}\nArchitecture: {program.Architecture}\nPlatform: {program.Platform}";

    private HashSet<Guid> runningSessions = [];
    private bool CanEditScripts() => SelectedSession is { } session && !runningSessions.Contains(session.Id);

    private bool CanEditProjectInputs() => SelectedSession is { JobId: null };

    private async Task AddProjectInputAsync(ProjectInputKind kind)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var path = kind switch
        {
            ProjectInputKind.Script when dialogs is not null => await Dialogs.ChooseOpenFileAsync("Add trusted script file"),
            ProjectInputKind.Metadata when dialogs is not null => await Dialogs.ChooseOpenFileAsync("Add metadata or FLIRT signatures (.pat, .sig)"),
            _ => await chooseBinary()
        };
        if (path is null) return;
        var updated = kind == ProjectInputKind.Metadata && Path.GetExtension(path).ToLowerInvariant() is ".sig" or ".pat"
            ? await client.EditLibraryAsync(new(session.Id, session.Revision, LibraryEdit.AddFile, path), token)
            : await client.EditProjectInputAsync(new(session.Id, kind, path, true, session.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        if (kind == ProjectInputKind.Script) await OpenProjectFileAsync(updated, path);
        Status = $"Added {Path.GetFileName(path)} to the project.";
        AppendActivity(Status);
    }

    private async Task RemoveProjectInputAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var node = SelectedProjectNode ?? throw new InvalidOperationException("Select a project input.");
        var (kind, path) = node.Kind switch
        {
            "Program" => (ProjectInputKind.Binary,
                (await client.GetProjectDetailsAsync(session.Id, token)).Programs.First(program => program.Id == node.ProgramId).Path),
            "MetadataFile" => (ProjectInputKind.Metadata, (string) node.Item!),
            "ScriptFile" => (ProjectInputKind.Script, (string) node.Item!),
            _ => throw new InvalidOperationException("Select a program, metadata file, or script.")
        };
        await client.EditProjectInputAsync(new(session.Id, kind, path, false, session.Revision), token);
        SelectedProjectNode = null;
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Removed {Path.GetFileName(path)} from the project; the file was not deleted.";
        AppendActivity(Status);
    }

    private async Task OpenImportsAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await LoadImportsDocumentAsync(session, program);
    }

    private async Task LoadImportsDocumentAsync(SessionInfo session, ProgramInfo program, bool activate = true)
    {
        var id = $"imports-{session.Id}-{program.Id}";
        var document = factory.OpenDocuments.OfType<ImportsDocument>().FirstOrDefault(item => item.Id == id)
            ?? factory.AddDocument(new ImportsDocument
            {
                Id = id, Title = $"Imports - {program.Name}", Text = "", SessionId = session.Id, Revision = session.Revision, CanClose = true
            }, activate);
        if (activate) factory.AddDocument(document, activate);
        var page = await client.GetImportsAsync(new(session.Id, program.Id, ExpectedRevision: session.Revision,
            SortBy: document.SortBy, Descending: document.Descending), token);
        document.Descriptor = new("imports", session.Id, program.Id);
        document.Imports.Clear();
        foreach (var import in page.Items) document.Imports.Add(import);
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.HasMore = page.NextOffset is not null;
        document.Reload = updated => LoadImportsDocumentAsync(updated, program, activate: false);
        document.NavigateCommand = Command(async () =>
        {
            var import = document.SelectedImport ?? throw new InvalidOperationException("Select an import.");
            var latest = Sessions.First(item => item.Id == document.SessionId);
            await LoadMemoryAsync(latest, program, import.Address);
        }, () => document.SelectedImport is not null);
        // ViewImportsPane: clicking the sorted column inverts the order; another column sorts ascending.
        document.SortCommand = new AsyncRelayCommand<string>(column => ExecuteAsync(async () =>
        {
            var sort = Enum.Parse<ImportSort>(column ?? throw new InvalidOperationException("Choose a column."));
            document.Descending = sort == document.SortBy && !document.Descending;
            document.SortBy = sort;
            await LoadImportsDocumentAsync(Sessions.First(item => item.Id == document.SessionId), program, activate: false);
        }, busy: true), _ => IsConnected && !IsBusy);
        document.LoadMoreCommand = Command(async () =>
        {
            page = await client.GetImportsAsync(new(document.SessionId, program.Id,
                page.NextOffset ?? throw new InvalidOperationException("No more imports."),
                ExpectedRevision: document.Revision, SortBy: document.SortBy, Descending: document.Descending), token);
            foreach (var import in page.Items) document.Imports.Add(import);
            document.HasMore = page.NextOffset is not null;
        }, () => document.HasMore);
    }

    private async Task MemoryAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await LoadMemoryAsync(session, program, Address);
    }

    private static string FormatMemory(MemoryChunk chunk) =>
        string.Join(Environment.NewLine, (chunk.Rows ?? throw new InvalidOperationException("The host did not provide memory row addresses."))
            .Select(row => $"{row.Address}  {string.Join(" ", row.Bytes.Select(value => value.ToString("X2"))),-47}  " +
                new string(row.Bytes.Select(value => value is >= 32 and < 127 ? (char)value : '.').ToArray())));

    private static string FormatDisassembly(DisassemblyPage page) =>
        string.Join(Environment.NewLine, page.Items.Select(FormatInstruction));

    private static string FormatInstruction(InstructionInfo instruction) =>
        $"{instruction.Address}  {Convert.ToHexString(instruction.Bytes),-24} {instruction.Text}" +
        (instruction.Annotation is { } text ? "  ; " + text.ReplaceLineEndings(Environment.NewLine + "; ") : "");

    private async Task DisassemblyAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await LoadDisassemblyAsync(session, program, Address);
    }

    private async Task LoadDisassemblyAsync(SessionInfo session, ProgramInfo program, string current, bool activate = true)
    {
        var page = await client.GetDisassemblyAsync(new(session.Id, program.Id, current, ExpectedRevision: session.Revision), token);
        var document = factory.AddSource($"disassembly-{session.Id}-{program.Id}-{current}", $"Disassembly {current}", FormatDisassembly(page), activate);
        document.Descriptor = new("disassembly", session.Id, program.Id, current);
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.Reload = updated => LoadDisassemblyAsync(updated, program, current, activate: false);
        document.HasMore = page.NextAddress is not null;
        document.LoadMoreCommand = new AsyncRelayCommand(() => ExecuteAsync(async () =>
        {
            page = await client.GetDisassemblyAsync(new(session.Id, program.Id,
                page.NextAddress ?? throw new InvalidOperationException("There are no more instructions."), ExpectedRevision: session.Revision), token);
            if (document.Revision != page.Revision)
                throw new HostException("StaleRevision", "This disassembly view changed while its page was loading.");
            document.Text += "\n" + FormatDisassembly(page);
            document.HasMore = page.NextAddress is not null;
        }), () => document.HasMore && IsConnected);
    }

    private async Task EditSignatureAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        var updated = await client.EditProcedureSignatureAsync(
            new(session.Id, procedure.Id, SignatureText, session.Revision), token);
        ReplaceSelected(updated);
        await LoadResultsAsync(updated);
        Status = $"Updated procedure signature; revision {updated.Revision}";
    }

    private async Task SetAnalysisOptionsAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var updated = await client.SetAnalysisOptionsAsync(
            new(session.Id, new(ExtractResources), session.Revision), token);
        ReplaceSelected(updated);
        Status = "Analysis options saved for this project.";
    }

    private Task SearchMemoryAsync()
    {
        var query = SearchQuery;
        return StartSearchAsync($"Search for {query}", SearchView.Data, (session, program) => (offset, view) =>
            client.SearchMemoryAsync(new(session.Id, program.Id, query, offset, ExpectedRevision: session.Revision, View: view), token));
    }

    private async Task NavigateSearchResultAsync(int direction)
    {
        var index = SelectedSearchHit is null ? (direction > 0 ? -1 : SearchHits.Count)
            : SearchHits.IndexOf(SelectedSearchHit);
        if (direction > 0 && index == SearchHits.Count - 1 && searchOffset is not null)
            await MoreSearchResultsAsync();
        var target = index + direction;
        if (target < 0 || target >= SearchHits.Count)
        {
            Status = direction > 0 ? "No more search results." : "No previous search results.";
            return;
        }
        var hit = SearchHits[target];
        SelectedSearchHit = hit;
        await OpenSearchResultAsync();
        if (SelectedSearchHit == hit) Status = $"Search result {target + 1}: {hit.Address}";
    }

    // AddressSearchResult navigates to the memory view; ProcedureSearchResult shows the code and the memory view.
    private async Task OpenSearchResultAsync()
    {
        var hit = SelectedSearchHit ?? throw new InvalidOperationException("Select a search result.");
        var (session, program) = SearchTarget();
        if (hit.ProcedureId is { } procedure)
            await OpenCodeAsync(session, procedure);
        await LoadMemoryAsync(session, program, hit.Address);
    }

    private async Task MoreSearchResultsAsync()
    {
        var offset = searchOffset ?? throw new InvalidOperationException("There are no more search results.");
        await ReadSearchPageAsync(offset, searchGeneration, SearchTarget().Session);
    }

    private async Task LoadCallGraphAsync()
    {
        CallGraphNodes.Clear();
        SelectedCallGraphNode = null;
        graphEdges.Clear();
        CallGraphEdges.Clear();
        CallGraphText = "";
        callGraphOffset = 0;
        await ReadCallGraphPageAsync(0);
        ResetHierarchy();
        NotifyCommands();
        factory.ShowTool("CallGraph");
    }

    private Task MoreCallGraphAsync() => ReadCallGraphPageAsync(
        callGraphOffset ?? throw new InvalidOperationException("There are no more call-graph nodes."));

    private async Task ReadCallGraphPageAsync(int offset)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var page = await client.GetCallGraphAsync(
            new(session.Id, program.Id, offset, ExpectedRevision: session.Revision), token);
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision)
            return;
        if (SelectedProgram?.Id != program.Id) return;
        var loaded = CallGraphNodes.Select(node => node.ProcedureId).ToHashSet();
        foreach (var node in page.Nodes)
            if (loaded.Add(node.ProcedureId))
                CallGraphNodes.Add(node);
        foreach (var edge in page.Edges)
            if (graphEdges.Add(edge)) CallGraphEdges.Add(edge);
        var names = CallGraphNodes.ToDictionary(node => node.ProcedureId, node => node.Name);
        CallGraphText = string.Join(Environment.NewLine, graphEdges
            .Select(edge => $"{names.GetValueOrDefault(edge.CallerId, edge.CallerId.ToString())} -> {names.GetValueOrDefault(edge.CalleeId, edge.CalleeId.ToString())}")
            .Order(StringComparer.Ordinal)
            .Take(10000));
        callGraphOffset = page.NextOffset;
        Status = $"Loaded {CallGraphNodes.Count} of {page.Total} call-graph procedures.";
        NotifyCommands();
    }

    private async Task OpenCallGraphProcedureAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var node = SelectedCallGraphNode ?? throw new InvalidOperationException("Select a call-graph procedure.");
        await OpenCodeAsync(session, node.ProcedureId);
    }

    private async Task LoadResourcesAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        Resources.Clear();
        SelectedResource = null;
        resourceOffset = 0;
        await ReadResourcePageAsync(session, program, 0);
        SelectedResource = Resources.FirstOrDefault();
        factory.ShowTool("Resources");
    }

    private async Task MoreResourcesAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await ReadResourcePageAsync(session, program,
            resourceOffset ?? throw new InvalidOperationException("There are no more resources."));
    }

    private async Task ReadResourcePageAsync(SessionInfo session, ProgramInfo program, int offset)
    {
        var page = await client.GetResourcesAsync(
            new(session.Id, program.Id, offset, ExpectedRevision: session.Revision), token);
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision)
            return;
        foreach (var resource in page.Items)
            Resources.Add(resource);
        resourceOffset = page.NextOffset;
        Status = $"Loaded {Resources.Count} of {page.Total} loader resources.";
        NotifyCommands();
    }

    private async Task OpenResourceAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var resource = SelectedResource ?? throw new InvalidOperationException("Select a resource.");
        await LoadResourceDocumentAsync(session, resource);
    }

    private async Task LoadResourceDocumentAsync(SessionInfo session, ResourceInfo resource, bool activate = true)
    {
        var id = $"resource-{resource.Id:N}";
        var preview = await client.PreviewResourceAsync(new(session.Id, resource.ProgramId, resource.Id, ExpectedRevision: session.Revision), token);
        var chunk = await client.ReadResourceAsync(new(session.Id, resource.ProgramId, resource.Id, ExpectedRevision: session.Revision), token);
        var document = factory.OpenDocuments.OfType<ResourceDocument>().FirstOrDefault(item => item.Id == id)
            ?? factory.AddDocument(new ResourceDocument { Id = id, Title = resource.Path, Text = "", Resource = resource, CanClose = true }, activate);
        if (activate) factory.AddDocument(document, activate);
        document.Resource = resource;
        document.Descriptor = new("resource", session.Id, resource.ProgramId,
            System.Text.Json.JsonSerializer.Serialize(resource, WireProtocol.Json));
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.Image = preview is { Kind: "Image", Image: { } image } ? CreateBitmap(image) : null;
        document.Preview = preview;
        document.SelectedTab = document.IsBinary ? 1 : 0;
        document.Text = FormatResource(chunk.Bytes, chunk.Offset);
        document.HasMore = chunk.NextOffset is not null;
        document.Reload = updated => LoadResourceDocumentAsync(updated, resource, activate: false);
        document.LoadMoreCommand = new AsyncRelayCommand(() => ExecuteAsync(async () =>
        {
            chunk = await client.ReadResourceAsync(new(session.Id, resource.ProgramId, resource.Id,
                chunk.NextOffset ?? throw new InvalidOperationException("There are no more resource bytes."),
                ExpectedRevision: session.Revision), token);
            if (document.Revision != chunk.Revision)
                throw new HostException("StaleRevision", "This resource changed while its page was loading.");
            document.Text += Environment.NewLine + FormatResource(chunk.Bytes, chunk.Offset);
            document.HasMore = chunk.NextOffset is not null;
        }), () => document.HasMore && IsConnected);
        document.SaveCommand = Command(async () =>
        {
            var extension = (resource.FileExtension ?? ".bin").TrimStart('.');
            var path = await Dialogs.ChooseSaveFileAsync("Save resource", extension, $"{resource.Name}.{extension}");
            if (path is null) return;
            var bytes = new List<byte>();
            for (int? offset = 0; offset is { } next;)
            {
                var page = await client.ReadResourceAsync(new(document.SessionId, resource.ProgramId, resource.Id, next, ExpectedRevision: document.Revision), token);
                bytes.AddRange(page.Bytes);
                offset = page.NextOffset;
            }
            await File.WriteAllBytesAsync(path, bytes.ToArray(), token);
            Status = $"Saved {resource.Path} to {path}.";
            AppendActivity(Status);
        }, () => dialogs is not null);
    }

    private static global::Avalonia.Media.Imaging.Bitmap? CreateBitmap(byte[] image)
    {
        try { return new global::Avalonia.Media.Imaging.Bitmap(new MemoryStream(image)); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException
            or IOException or global::System.Runtime.InteropServices.ExternalException) { return null; }
    }

    // The Forms memory control's layout: offset, hexadecimal bytes and printable characters.
    private static string FormatResource(byte[] bytes, int offset) =>
        string.Join(Environment.NewLine, bytes.Chunk(16).Select((row, index) =>
            $"{offset + index * 16:X8}  {string.Join(" ", row.Select(value => value.ToString("X2"))),-47}  " +
            new string(row.Select(value => value is >= 0x20 and < 0x7F ? (char) value : '.').ToArray())));

    private void ClearProgramViews(bool keepHierarchy = false)
    {
        if (!keepHierarchy) ResetHierarchy();
        ++searchGeneration;
        Address = "";
        SelectedRegion = null;
        SelectedSearchHit = null;
        SelectedCallGraphNode = null;
        SelectedResource = null;
        MemoryRegions.Clear();
        SearchHits.Clear();
        SelectedSearchItems.Clear();
        searchSource = null;
        CallGraphNodes.Clear();
        Resources.Clear();
        CallGraphText = "";
        searchOffset = null;
        callGraphOffset = null;
        resourceOffset = null;
        graphEdges.Clear();
        CallGraphEdges.Clear();
        NotifyCommands();
    }

    private async Task CancelAsync()
    {
        await client.CancelJobAsync(activeJob ?? throw new InvalidOperationException("No analysis job is active."), token);
        AppendActivity("Cancellation requested.");
    }

    private async Task ExecuteAsync(Func<Task> operation, bool busy = false)
    {
        if (busy) IsBusy = true;
        try { await operation(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { Report(exception); }
        finally
        {
            if (busy)
            {
                IsBusy = false;
                if (deferred is { } state && !token.IsCancellationRequested)
                {
                    deferred = null;
                    try { await ApplyStateAsync(await client.GetStateAsync(token)); }
                    catch (Exception exception) { Report(exception); }
                }
            }
        }
    }

    private void Report(Exception exception)
    {
        Status = exception.Message;
        while (allDiagnostics.Count >= 256) allDiagnostics.RemoveAt(0);
        allDiagnostics.Add(new("error", exception.Message, null));
        ApplyDiagnosticFilter();
        AppendActivity($"Error: {exception.Message}");
        Console.Error.WriteLine(exception);
    }

    private void AppendActivity(string message)
    {
        var text = $"{Activity}{DateTime.Now:T} {message}{Environment.NewLine}";
        Activity = text.Length > 65536 ? text[^65536..] : text;
        OnPropertyChanged(nameof(ConsoleText));
    }

    private void ResetLayout()
    {
        var documents = factory.OpenDocuments.Where(document => document.CanClose).ToArray();
        foreach (var document in documents) factory.RemoveDockable(document, collapse: false);
        foreach (var window in Layout.Windows?.ToArray() ?? []) window.Exit();
        factory = new WorkspaceLayout(this);
        Layout = factory.CreateLayout();
        factory.InitLayout(Layout);
        foreach (var document in documents) factory.RestoreDocument(document);
    }

    private void CloseAllDocuments()
    {
        foreach (var document in factory.OpenDocuments.Where(document => document.CanClose))
            factory.CloseDockable(document);
    }

    public void ReportWorkspaceError(Exception exception) => Report(exception);
    public void SaveWorkspacePreferences()
    {
        // Closing the startup picker must not overwrite previously saved documents.
        if (IsSharedHost && !layoutRestored && (Sessions.Count == 0 || (IsBusy && preferences?.Data.Layout is not null))) return;
        if (preferences is not null) preferences.UpdateLayout(factory.CaptureLayout(Layout));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
