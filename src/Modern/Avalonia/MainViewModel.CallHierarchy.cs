using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record CallLink(CallTarget Target, bool Visited)
{
    public FontWeight Weight => Visited ? FontWeight.Normal : FontWeight.Bold;
}

public sealed class CallBranch(string title) : ObservableObject
{
    private CallLink? selected;
    private int total;
    public string Heading => $"{title} ({Items.Count:N0}/{total:N0})";
    public ObservableCollection<CallLink> Items { get; } = [];
    public CallLink? Selected
    {
        get => selected;
        set { if (SetProperty(ref selected, value)) NavigateCommand.NotifyCanExecuteChanged(); }
    }
    public IAsyncRelayCommand NavigateCommand { get; internal set; } = null!;
    public IAsyncRelayCommand MoreCommand { get; internal set; } = null!;
    public bool HasMore => NextOffset.HasValue;
    internal int? NextOffset { get; private set; }

    internal void Update(CallNeighbors page, Func<CallTarget, bool> visited, bool append)
    {
        if (!append)
        {
            Selected = null;
            Items.Clear();
        }
        foreach (var target in page.Items) Items.Add(new(target, visited(target)));
        NextOffset = page.NextOffset;
        OnPropertyChanged(nameof(HasMore));
        total = page.Total;
        OnPropertyChanged(nameof(Heading));
        MoreCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class MainViewModel
{
    private readonly List<CallTarget> callHistory = [];
    private readonly HashSet<(Guid?, string?)> visitedCalls = [];
    private int callIndex = -1;
    private CallHierarchyPage? hierarchy;

    public CallBranch Callers { get; } = new("Calling procedures");
    public CallBranch Callees { get; } = new("Called procedures");
    public CallHierarchyPage? Hierarchy
    {
        get => hierarchy;
        private set { if (SetProperty(ref hierarchy, value)) OnPropertyChanged(nameof(ShowingHierarchy)); }
    }
    public bool ShowingHierarchy => Hierarchy is not null;
    public IAsyncRelayCommand CallBackCommand { get; private set; } = null!;
    public IAsyncRelayCommand CallForwardCommand { get; private set; } = null!;
    public IAsyncRelayCommand OpenFocusedCallCommand { get; private set; } = null!;

    private void InitializeCallHierarchy()
    {
        ShowCallHierarchyCommand = Command(() =>
        {
            var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
            return FocusCallAsync(new(procedure.Id, procedure.Name, procedure.Address));
        }, () => HasProcedure);
        CallBackCommand = Command(() => FocusCallAsync(callHistory[callIndex - 1], callIndex - 1), () => callIndex > 0);
        CallForwardCommand = Command(() => FocusCallAsync(callHistory[callIndex + 1], callIndex + 1),
            () => callIndex + 1 < callHistory.Count);
        OpenFocusedCallCommand = Command(() => OpenCodeAsync(SelectedSession!, Hierarchy!.Focus.ProcedureId!.Value),
            () => Hierarchy?.Focus.ProcedureId is not null);
        foreach (var branch in new[] { Callers, Callees })
        {
            branch.NavigateCommand = Command(() => FocusCallAsync(branch.Selected!.Target), () => branch.Selected is not null);
            branch.MoreCommand = Command(() => FocusCallAsync(Hierarchy!.Focus, append: branch), () => branch.NextOffset.HasValue);
        }
    }

    private static (Guid?, string?) CallKey(CallTarget target) =>
        (target.ProcedureId, target.ProcedureId is null ? target.Name : null);

    private void ResetHierarchy()
    {
        if (Hierarchy is null) return;
        Hierarchy = null;
        visitedCalls.Clear();
        callHistory.Clear();
        callIndex = -1;
        Callers.Update(new([], 0, null), _ => false, false);
        Callees.Update(new([], 0, null), _ => false, false);
    }

    private async Task RefreshHierarchyAsync()
    {
        if (Hierarchy is null || Hierarchy.Revision == SelectedSession?.Revision) return;
        if (SelectedSession?.AnalysisStage >= AnalysisStage.Scanned)
        {
            try { await FocusCallAsync(Hierarchy.Focus, callIndex, refresh: true); return; }
            catch (HostException ex) when (ex.Code == "UnknownProcedure") { }
        }
        ResetHierarchy();
        NotifyCommands();
    }

    private async Task FocusCallAsync(CallTarget target, int? historyIndex = null, CallBranch? append = null, bool refresh = false)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a session.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var page = await client.GetCallHierarchyAsync(new(session.Id, program.Id, target.ProcedureId,
            target.ProcedureId is null ? target.Name : null,
            CallerOffset: append == Callers ? Callers.NextOffset!.Value : 0,
            CalleeOffset: append == Callees ? Callees.NextOffset!.Value : 0,
            ExpectedRevision: session.Revision), token);
        if (SelectedSession?.Id != session.Id || SelectedSession.Revision != page.Revision || SelectedProgram?.Id != program.Id)
            return;

        if (append is null)
        {
            // Commit history only after the host has resolved the target at this revision.
            if (historyIndex.HasValue) callIndex = historyIndex.Value;
            else if (callIndex < 0 || CallKey(callHistory[callIndex]) != CallKey(page.Focus))
            {
                callHistory.RemoveRange(callIndex + 1, callHistory.Count - callIndex - 1);
                callHistory.Add(page.Focus);
                ++callIndex;
            }
            visitedCalls.Add(CallKey(page.Focus));
            Hierarchy = page;
            if (!refresh)
            {
                SelectedCallGraphNode = page.Focus.ProcedureId is Guid id ? new(id, page.Focus.Name, page.Focus.Address!) : null;
                factory.ShowTool("CallGraph");
            }
        }
        bool Visited(CallTarget node) => visitedCalls.Contains(CallKey(node));
        if (append != Callees) Callers.Update(page.Callers, Visited, append == Callers);
        if (append != Callers) Callees.Update(page.Callees, Visited, append == Callees);
        NotifyCommands();
    }
}
