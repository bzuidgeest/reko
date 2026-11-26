using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly HostClient client;
    private readonly Func<Task<string?>> chooseBinary;
    private readonly Func<FormatCatalog, Task<RawImageOptions?>>? chooseRawOptions;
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
    private Guid? activeJob;
    private int? procedureOffset;
    private bool isBusy;
    private bool connected;
    private bool disposed;
    private string status = "Connecting to host...";
    private string activity = "";
    private string address = "";
    private string renameText = "";

    public MainViewModel(HostClient client, Func<Task<string?>> chooseBinary,
        Func<FormatCatalog, Task<RawImageOptions?>>? chooseRawOptions = null)
    {
        this.client = client;
        this.chooseBinary = chooseBinary;
        this.chooseRawOptions = chooseRawOptions;
        token = lifetime.Token;
        factory = new WorkspaceLayout(this);
        layout = factory.CreateLayout();
        factory.InitLayout(layout);
        OpenCommand = Command(OpenAsync, () => true);
        OpenRawCommand = Command(OpenRawAsync, () => chooseRawOptions is not null);
        RefreshCommand = Command(async () => await ApplyStateAsync(await client.GetStateAsync(token)), () => true);
        DecompileCommand = Command(DecompileAsync, () => SelectedSession is not null);
        CancelCommand = new AsyncRelayCommand(() => ExecuteAsync(CancelAsync), () => activeJob is not null && IsConnected);
        OpenProcedureCommand = Command(OpenProcedureAsync, () => SelectedProcedure is not null);
        RenameCommand = Command(RenameAsync, () => SelectedProcedure is not null && !string.IsNullOrWhiteSpace(RenameText));
        MoreProceduresCommand = Command(MoreProceduresAsync, () => procedureOffset is not null);
        OpenOutputCommand = Command(OpenOutputAsync, () => SelectedOutput is not null);
        MemoryMapCommand = Command(MemoryMapAsync, () => SelectedProgram is not null);
        MemoryCommand = Command(MemoryAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(Address));
        DisassemblyCommand = Command(DisassemblyAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(Address));
        ResetLayoutCommand = new RelayCommand(ResetLayout);
    }

    private IAsyncRelayCommand Command(Func<Task> operation, Func<bool> enabled) =>
        new AsyncRelayCommand(() => ExecuteAsync(operation, busy: true), () => IsConnected && !IsBusy && enabled());

    public ObservableCollection<SessionInfo> Sessions { get; } = [];
    public ObservableCollection<ProcedureInfo> Procedures { get; } = [];
    public ObservableCollection<OutputInfo> Outputs { get; } = [];
    public ObservableCollection<MemoryRegionInfo> MemoryRegions { get; } = [];
    public ObservableCollection<DiagnosticInfo> Diagnostics { get; } = [];
    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand OpenRawCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand DecompileCommand { get; }
    public IAsyncRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand OpenProcedureCommand { get; }
    public IAsyncRelayCommand RenameCommand { get; }
    public IAsyncRelayCommand MoreProceduresCommand { get; }
    public IAsyncRelayCommand OpenOutputCommand { get; }
    public IAsyncRelayCommand MemoryMapCommand { get; }
    public IAsyncRelayCommand MemoryCommand { get; }
    public IAsyncRelayCommand DisassemblyCommand { get; }
    public IRelayCommand ResetLayoutCommand { get; }
    public IRootDock Layout { get => layout; private set => SetProperty(ref layout, value); }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string Activity { get => activity; private set => SetProperty(ref activity, value); }
    public string Address { get => address; set { SetProperty(ref address, value); NotifyCommands(); } }
    public string RenameText { get => renameText; set { SetProperty(ref renameText, value); NotifyCommands(); } }
    public bool IsConnected { get => connected; private set { SetProperty(ref connected, value); NotifyCommands(); } }
    public bool IsBusy { get => isBusy; private set { SetProperty(ref isBusy, value); NotifyCommands(); } }

    private void NotifyCommands()
    {
        foreach (var command in new[] { OpenCommand, OpenRawCommand, RefreshCommand, DecompileCommand, CancelCommand,
            OpenProcedureCommand, RenameCommand, MoreProceduresCommand, OpenOutputCommand, MemoryMapCommand, MemoryCommand, DisassemblyCommand })
            command?.NotifyCanExecuteChanged();
        foreach (var document in factory.OpenDocuments)
            document.LoadMoreCommand?.NotifyCanExecuteChanged();
    }

    public SessionInfo? SelectedSession
    {
        get => selectedSession;
        set
        {
            if (!SetProperty(ref selectedSession, value))
                return;
            SelectedProgram = value?.Programs.FirstOrDefault();
            SelectedProcedure = null;
            SelectedOutput = null;
            Procedures.Clear();
            Outputs.Clear();
            MemoryRegions.Clear();
            procedureOffset = null;
            NotifyCommands();
            if (!IsBusy && value is not null)
                _ = ExecuteAsync(() => LoadResultsAsync(value));
        }
    }
    public ProgramInfo? SelectedProgram { get => selectedProgram; set { SetProperty(ref selectedProgram, value); NotifyCommands(); } }
    public ProcedureInfo? SelectedProcedure
    {
        get => selectedProcedure;
        set
        {
            SetProperty(ref selectedProcedure, value);
            RenameText = value?.Name ?? "";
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

    public Task ConnectAsync() => ExecuteAsync(async () =>
    {
        var state = await client.GetStateAsync(token);
        IsConnected = true;
        await ApplyStateAsync(state);
        Status = "Connected. Sessions and edits are shared with other clients.";
        watching ??= WatchAsync();
    });

    private async Task WatchAsync()
    {
        try
        {
            await foreach (var update in client.WatchStateAsync(token))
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
        var previous = SelectedSession;
        var selectedId = previous?.Id;
        var items = state.Sessions.Select(snapshot => snapshot.Session).ToArray();
        for (var i = Sessions.Count - 1; i >= 0; --i)
            if (!items.Any(item => item.Id == Sessions[i].Id))
                Sessions.RemoveAt(i);
        foreach (var item in items)
        {
            var index = Sessions.ToList().FindIndex(existing => existing.Id == item.Id);
            if (index < 0) Sessions.Add(item);
            else if (Sessions[index].Revision != item.Revision) Sessions[index] = item;
        }
        var selection = Sessions.FirstOrDefault(item => item.Id == selectedId) ?? Sessions.FirstOrDefault();
        selectedSession = selection;
        OnPropertyChanged(nameof(SelectedSession));
        SelectedProgram = selection?.Programs.FirstOrDefault(program => program.Id == selectedProgram?.Id)
            ?? selection?.Programs.FirstOrDefault();
        NotifyCommands();
        if (selection is not null && (previous?.Id != selection.Id || previous.Revision != selection.Revision))
            await LoadResultsAsync(selection);
        foreach (var document in factory.OpenDocuments)
        {
            var updated = items.FirstOrDefault(item => item.Id == document.SessionId);
            if (updated is not null && updated.Revision != document.Revision
                && state.Sessions.First(item => item.Session.Id == updated.Id).Job?.State == JobState.Completed
                && document.Reload is { } reload)
                await reload(updated);
        }
    }

    private async Task OpenAsync()
    {
        var path = await chooseBinary();
        if (path is null) return;
        var session = await client.OpenBinaryAsync(path, token);
        Sessions.Add(session);
        SelectedSession = session;
        Status = $"Loaded {session.Programs.Count} program(s): {Path.GetFileName(path)}";
        AppendActivity(Status);
    }

    private async Task OpenRawAsync()
    {
        var path = await chooseBinary();
        if (path is null) return;
        var options = await (chooseRawOptions ?? throw new InvalidOperationException("No raw-image dialog is configured."))(
            await client.GetFormatsAsync(token));
        if (options is null) return;
        var session = await client.OpenRawAsync(path, options, token);
        Sessions.Add(session);
        SelectedSession = session;
        Status = $"Loaded raw image: {Path.GetFileName(path)}";
    }

    private async Task DecompileAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        session = await client.GetSessionAsync(session.Id, token);
        var job = session.JobId is { } existing ? await client.GetJobAsync(existing, token) : await client.DecompileAsync(session.Id, token);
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
                throw new InvalidOperationException(job.Error ?? "Analysis failed.");
            if (job.State == JobState.Cancelled) { Status = "Cancelled"; return; }
            session = await client.GetSessionAsync(session.Id, token);
            ReplaceSelected(session);
            await LoadResultsAsync(session);
            if (SelectedOutput is not null)
                await OpenOutputAsync();
            Status = $"Completed - {Procedures.Count} procedures loaded, {Outputs.Count} documents";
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
        SelectedProgram ??= session.Programs.FirstOrDefault();
        SelectedProcedure = procedure;
    }

    private void ShowDiagnostics(JobInfo job)
    {
        Diagnostics.Clear();
        foreach (var diagnostic in job.Diagnostics) Diagnostics.Add(diagnostic);
        if (job.OmittedDiagnostics > 0)
            Diagnostics.Add(new("warning", $"{job.OmittedDiagnostics} additional diagnostics omitted.", null));
    }

    private async Task LoadResultsAsync(SessionInfo session)
    {
        if (session.JobId is not { } jobId) return;
        var job = await client.GetJobAsync(jobId, token);
        if (job.State != JobState.Completed) return;
        var page = await client.CallAsync<ProcedurePage>("procedures.list", new ProcedureRequest(session.Id, ExpectedRevision: session.Revision), token);
        var outputs = await client.ListOutputsAsync(session.Id, token);
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != session.Revision) return;
        var selectedId = SelectedProcedure?.Id;
        Procedures.Clear();
        foreach (var procedure in page.Items) Procedures.Add(procedure);
        procedureOffset = page.NextOffset;
        Outputs.Clear();
        foreach (var output in outputs) Outputs.Add(output);
        SelectedProcedure = Procedures.FirstOrDefault(procedure => procedure.Id == selectedId);
        SelectedOutput = Outputs.FirstOrDefault(output => output.Name.EndsWith(".c", StringComparison.Ordinal)) ?? Outputs.FirstOrDefault();
        NotifyCommands();
        foreach (var document in factory.OpenDocuments)
            if (document.SessionId == session.Id && document.Revision != session.Revision && document.Reload is { } reload)
                await reload(session);
    }

    private async Task MoreProceduresAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var offset = procedureOffset ?? throw new InvalidOperationException("There are no more procedures.");
        var page = await client.CallAsync<ProcedurePage>("procedures.list", new ProcedureRequest(session.Id, offset, ExpectedRevision: session.Revision), token);
        foreach (var procedure in page.Items) Procedures.Add(procedure);
        procedureOffset = page.NextOffset;
        NotifyCommands();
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
        await LoadSourceAsync(session, procedure.Id, procedure.Name + ".c", procedure: true);
    }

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
    }

    private async Task MemoryAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await LoadMemoryAsync(session, program, Address);
    }

    private async Task LoadMemoryAsync(SessionInfo session, ProgramInfo program, string current, bool activate = true)
    {
        var chunk = await client.ReadMemoryAsync(new(session.Id, program.Id, current, ExpectedRevision: session.Revision), token);
        var document = factory.AddSource($"memory-{session.Id}-{program.Id}-{current}", $"Memory {current}", FormatMemory(chunk), activate);
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.Reload = updated => LoadMemoryAsync(updated, program, current, activate: false);
        document.HasMore = chunk.NextAddress is not null;
        document.LoadMoreCommand = new AsyncRelayCommand(() => ExecuteAsync(async () =>
        {
            chunk = await client.ReadMemoryAsync(new(session.Id, program.Id,
                chunk.NextAddress ?? throw new InvalidOperationException("There are no more bytes."), ExpectedRevision: session.Revision), token);
            if (document.Revision != chunk.Revision)
                throw new HostException("StaleRevision", "This memory view changed while its page was loading.");
            document.Text += "\n" + FormatMemory(chunk);
            document.HasMore = chunk.NextAddress is not null;
        }), () => document.HasMore && IsConnected);
    }

    private static string FormatMemory(MemoryChunk chunk) =>
        $"{chunk.Address}\n{string.Join("\n", chunk.Bytes.Chunk(16).Select(row => string.Join(" ", row.Select(value => value.ToString("X2")))))}";

    private async Task DisassemblyAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        await LoadDisassemblyAsync(session, program, Address);
    }

    private async Task LoadDisassemblyAsync(SessionInfo session, ProgramInfo program, string current, bool activate = true)
    {
        var page = await client.GetDisassemblyAsync(new(session.Id, program.Id, current, ExpectedRevision: session.Revision), token);
        static string Format(DisassemblyPage page) => string.Join("\n", page.Items.Select(instruction =>
            $"{instruction.Address}  {Convert.ToHexString(instruction.Bytes),-24} {instruction.Text}"));
        var document = factory.AddSource($"disassembly-{session.Id}-{program.Id}-{current}", $"Disassembly {current}", Format(page), activate);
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
            document.Text += "\n" + Format(page);
            document.HasMore = page.NextAddress is not null;
        }), () => document.HasMore && IsConnected);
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
        while (Diagnostics.Count >= 256) Diagnostics.RemoveAt(0);
        Diagnostics.Add(new("error", exception.Message, null));
        AppendActivity($"Error: {exception.Message}");
        Console.Error.WriteLine(exception);
    }

    private void AppendActivity(string message)
    {
        var text = $"{Activity}{DateTime.Now:T} {message}{Environment.NewLine}";
        Activity = text.Length > 65536 ? text[^65536..] : text;
    }

    private void ResetLayout()
    {
        var documents = factory.Documents.VisibleDockables?.OfType<SourceDocument>().Where(document => document.CanClose).ToArray() ?? [];
        factory = new WorkspaceLayout(this);
        Layout = factory.CreateLayout();
        factory.InitLayout(Layout);
        foreach (var document in documents) factory.RestoreDocument(document);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
