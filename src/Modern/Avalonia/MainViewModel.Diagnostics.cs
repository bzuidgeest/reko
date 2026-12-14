using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed partial class MainViewModel
{
    private readonly List<DiagnosticInfo> allDiagnostics = [];
    private DiagnosticFilter diagnosticFilter;
    private int omittedDiagnostics;
    private IReadOnlyDictionary<string, string> consoleOutput = new Dictionary<string, string>();
    private string consoleSource = "Activity";

    public ObservableCollection<object> SelectedDiagnosticItems { get; } = [];
    public IAsyncRelayCommand FilterDiagnosticsCommand { get; }
    public IAsyncRelayCommand DiagnosticStackCommand { get; }
    public IAsyncRelayCommand CopyDiagnosticsCommand { get; }
    public IRelayCommand SelectDiagnosticsCommand { get; }
    public string DiagnosticCount => $"{Diagnostics.Count} of {allDiagnostics.Count}" +
        (omittedDiagnostics > 0 ? $" ({omittedDiagnostics} omitted)" : "");
    public ObservableCollection<string> ConsoleSources { get; } = ["Activity"];
    public string ConsoleSource
    {
        get => consoleSource;
        set
        {
            if (value is not null && SetProperty(ref consoleSource, value)) OnPropertyChanged(nameof(ConsoleText));
        }
    }
    public string ConsoleText => consoleOutput.GetValueOrDefault(ConsoleSource) ?? Activity;

    private void ClearDiagnostics() => ShowDiagnostics(new DiagnosticReport([], 0, new Dictionary<string, string>()));

    private void ShowDiagnostics(JobInfo job)
    {
        if (SelectedSession?.Id == job.SessionId)
            ShowDiagnostics(job.Report());
    }

    private void ShowDiagnostics(DiagnosticReport report)
    {
        allDiagnostics.Clear();
        allDiagnostics.AddRange(report.Items);
        omittedDiagnostics = report.Omitted;
        ApplyDiagnosticFilter();
        consoleOutput = report.ConsoleOutput;
        if (!consoleOutput.ContainsKey(ConsoleSource)) ConsoleSource = "Activity";
        foreach (var source in ConsoleSources.Skip(1).Where(s => !consoleOutput.ContainsKey(s)).ToArray())
            ConsoleSources.Remove(source);
        foreach (var source in consoleOutput.Keys)
            if (!ConsoleSources.Contains(source)) ConsoleSources.Add(source);
        OnPropertyChanged(nameof(ConsoleText));
    }

    private void ApplyDiagnosticFilter()
    {
        var visible = allDiagnostics.Where(diagnosticFilter.Matches).ToArray();
        if (!Diagnostics.SequenceEqual(visible))
        {
            SelectedDiagnosticItems.Clear();
            SelectedDiagnostic = null;
            Diagnostics.Clear();
            foreach (var item in visible) Diagnostics.Add(item);
        }
        OnPropertyChanged(nameof(DiagnosticCount));
    }

    private async Task FilterDiagnosticsAsync()
    {
        if (await Dialogs.FilterDiagnosticsAsync(diagnosticFilter) is not { } filter) return;
        diagnosticFilter = filter;
        ApplyDiagnosticFilter();
        preferences?.UpdateDiagnosticFilter(filter);
    }

    private Task CopyDiagnosticsAsync()
    {
        var items = SelectedDiagnosticItems.OfType<DiagnosticInfo>().ToArray();
        if (items.Length == 0 && SelectedDiagnostic is { } item) items = [item];
        return Dialogs.SetClipboardTextAsync(string.Join(Environment.NewLine,
            items.Select(d => $"{d.Severity}\t{d.Location}\t{d.Message}")));
    }

    private async Task OpenDiagnosticStackAsync()
    {
        var session = SelectedSession!;
        var frames = SelectedDiagnostic!.Target!.Frames!;
        var choices = frames.Select((f, index) => (index.ToString(), $"{f.MethodName}  {f.FileName}:{f.LineNumber}")).ToArray();
        if (await Dialogs.ChooseAsync("Stack trace", "Open a project file at this frame", choices, "0") is not { } choice) return;
        var frame = frames[int.Parse(choice)];
        if (frame.ProjectPath is null) { Status = "This frame is outside the project."; return; }
        await OpenProjectFileAsync(session, frame.ProjectPath, line: frame.LineNumber);
    }

    private async Task NavigateDiagnosticAsync()
    {
        var session = SelectedSession!;
        var target = SelectedDiagnostic!.Target!;
        if (target.Path is { } path)
        {
            await OpenProjectFileAsync(session, path, line: target.LineNumber);
            return;
        }
        var program = session.Programs.Single(p => p.Id == target.ProgramId);
        SelectedProgram = program;
        Address = target.Address!;
        if (target.ProcedureId is { } procedure)
        {
            await OpenCodeAsync(session, procedure);
            var document = OpenDocuments.OfType<CodeDocument>().Single(d => d.Id == $"code-{session.Id:N}-{procedure:N}");
            document.ShowGraph = false;
            await NavigateCodeViewAsync(document, target.Address!, 0);
        }
        else
        {
            await LoadMemoryAsync(session, program, target.Address!);
            if (target.Kind == DiagnosticKind.JumpTable)
            {
                Status = $"Jump table at {target.Vector ?? "unknown"} ({target.Architecture}, stride {target.Stride})";
                if (dialogs is not null) await EditJumpTableAsync(session, program, target.Address!, target);
            }
        }
    }
}
