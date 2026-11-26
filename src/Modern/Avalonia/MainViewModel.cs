using System.Collections.ObjectModel;
using System.Text;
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
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken lifetimeToken;
    private bool disposed;
    private WorkspaceLayout factory;
    private SessionInfo? selectedSession;
    private bool isBusy;
    private string status = "Connecting to host...";
    private string activity = "";
    private IRootDock layout;
    private Guid? activeJob;

    public MainViewModel(HostClient client, Func<Task<string?>> chooseBinary)
    {
        this.client = client;
        this.chooseBinary = chooseBinary;
        lifetimeToken = lifetime.Token;
        factory = new WorkspaceLayout(this);
        layout = factory.CreateLayout();
        factory.InitLayout(layout);
        OpenCommand = new AsyncRelayCommand(() => ExecuteAsync(OpenAsync), () => !IsBusy);
        RefreshCommand = new AsyncRelayCommand(() => ExecuteAsync(RefreshAsync), () => !IsBusy);
        DecompileCommand = new AsyncRelayCommand(() => ExecuteAsync(DecompileAsync), () => SelectedSession is not null && !IsBusy);
        CancelCommand = new AsyncRelayCommand(() => ExecuteAsync(CancelAsync), () => activeJob is not null);
        ResetLayoutCommand = new RelayCommand(ResetLayout);
    }

    public ObservableCollection<SessionInfo> Sessions { get; } = [];
    public ObservableCollection<ProcedureInfo> Procedures { get; } = [];
    public ObservableCollection<DiagnosticInfo> Diagnostics { get; } = [];
    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand DecompileCommand { get; }
    public IAsyncRelayCommand CancelCommand { get; }
    public IRelayCommand ResetLayoutCommand { get; }
    public IRootDock Layout { get => layout; private set => SetProperty(ref layout, value); }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string Activity { get => activity; private set => SetProperty(ref activity, value); }
    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            SetProperty(ref isBusy, value);
            OpenCommand.NotifyCanExecuteChanged();
            RefreshCommand.NotifyCanExecuteChanged();
            DecompileCommand.NotifyCanExecuteChanged();
        }
    }
    public SessionInfo? SelectedSession
    {
        get => selectedSession;
        set
        {
            if (SetProperty(ref selectedSession, value))
            {
                Procedures.Clear();
                DecompileCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public Task ConnectAsync() => ExecuteAsync(async () =>
    {
        await client.GetHostInfoAsync(lifetimeToken);
        await RefreshAsync();
        Status = "Connected. Open a binary to begin.";
    });

    private async Task OpenAsync()
    {
        var path = await chooseBinary();
        if (path is null)
            return;
        IsBusy = true;
        try
        {
            Status = $"Opening {Path.GetFileName(path)}...";
            var session = await client.OpenBinaryAsync(path, lifetimeToken);
            Sessions.Add(session);
            SelectedSession = session;
            Status = $"Loaded {session.Programs[0].Architecture}: {Path.GetFileName(path)}";
            AppendActivity(Status);
        }
        finally { IsBusy = false; }
    }

    private async Task RefreshAsync()
    {
        var previous = SelectedSession?.Id;
        var sessions = await client.ListSessionsAsync(lifetimeToken);
        Sessions.Clear();
        foreach (var session in sessions)
            Sessions.Add(session);
        SelectedSession = Sessions.FirstOrDefault(session => session.Id == previous) ?? Sessions.FirstOrDefault();
        Status = $"Connected - {Sessions.Count} session(s)";
    }

    private async Task DecompileAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a binary session.");
        IsBusy = true;
        try
        {
            var currentSession = await client.GetSessionAsync(session.Id, lifetimeToken);
            var job = currentSession.JobId is { } existing
                ? await client.GetJobAsync(existing, lifetimeToken)
                : await client.DecompileAsync(session.Id, lifetimeToken);
            activeJob = job.Id;
            CancelCommand.NotifyCanExecuteChanged();
            while (true)
            {
                Status = job.Stage;
                Diagnostics.Clear();
                foreach (var diagnostic in job.Diagnostics)
                    Diagnostics.Add(diagnostic);
                if (job.OmittedDiagnostics > 0)
                    Diagnostics.Add(new("warning", $"{job.OmittedDiagnostics} additional diagnostics omitted by the host.", null));
                if (job.State is JobState.Completed or JobState.Failed or JobState.Cancelled)
                    break;
                await Task.Delay(250, lifetimeToken);
                job = await client.GetJobAsync(job.Id, lifetimeToken);
            }
            if (job.State == JobState.Failed)
                throw new InvalidOperationException(job.Error ?? "Analysis failed; see diagnostics.");
            if (job.State == JobState.Cancelled)
            {
                AppendActivity("Analysis cancelled.");
                return;
            }
            var updated = await client.GetSessionAsync(session.Id, lifetimeToken);
            var index = Sessions.IndexOf(session);
            if (index >= 0)
                Sessions[index] = updated;
            SelectedSession = updated;
            Procedures.Clear();
            int? offset = 0;
            while (offset is { } current)
            {
                var page = await client.GetProceduresAsync(session.Id, current, token: lifetimeToken);
                foreach (var procedure in page.Items)
                    Procedures.Add(procedure);
                offset = page.NextOffset;
            }
            var outputs = await client.ListOutputsAsync(session.Id, lifetimeToken);
            foreach (var output in outputs.OrderBy(output => output.Name.EndsWith(".c", StringComparison.Ordinal) ? 1 : 0))
            {
                var text = new StringBuilder();
                int? next = 0;
                while (next is { } current)
                {
                    var chunk = await client.GetOutputAsync(session.Id, output.Id, current, token: lifetimeToken);
                    text.Append(chunk.Text);
                    next = chunk.NextOffset;
                }
                factory.AddSource(output.Id.ToString(), output.Name, text.ToString());
            }
            Status = $"Completed - {Procedures.Count} procedures, {outputs.Length} documents";
            AppendActivity(Status);
        }
        finally
        {
            activeJob = null;
            CancelCommand.NotifyCanExecuteChanged();
            IsBusy = false;
        }
    }

    private async Task CancelAsync()
    {
        if (activeJob is not { } id)
            throw new InvalidOperationException("No analysis job is active.");
        await client.CancelJobAsync(id, lifetimeToken);
        AppendActivity("Cancellation requested; waiting for the engine.");
    }

    private async Task ExecuteAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Status = exception.Message;
            Diagnostics.Add(new("error", exception.Message, null));
            AppendActivity($"Error: {exception.Message}");
            Console.Error.WriteLine(exception);
        }
    }

    private void AppendActivity(string message)
    {
        var text = $"{Activity}{DateTime.Now:T} {message}{Environment.NewLine}";
        Activity = text.Length > 65536 ? text[^65536..] : text;
    }
    private void ResetLayout()
    {
        factory = new WorkspaceLayout(this);
        Layout = factory.CreateLayout();
        factory.InitLayout(Layout);
    }
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
