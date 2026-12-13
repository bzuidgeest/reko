using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// Windows Forms analysis phases (Restart, Next Phase, Finish Decompilation) and the combined code view documents.
public sealed partial class MainViewModel
{
    private const int ListingPageSize = 300;
    private const int CodePageSize = 2000;

    public IAsyncRelayCommand RestartCommand { get; private set; } = null!;
    public IAsyncRelayCommand NextPhaseCommand { get; private set; } = null!;
    public IAsyncRelayCommand ShowUnscannedCommand { get; private set; } = null!;

    // The Forms Next Phase command is labelled with the work it performs next.
    public string NextPhaseText => SelectedSession?.AnalysisStage switch
    {
        AnalysisStage.Scanned => "Analyze _data flow",
        AnalysisStage.Analyzed => "Reconstruct data _types",
        AnalysisStage.Completed => "_Next phase",
        _ => "_Scan program"
    };
    public string PhaseText => SelectedSession is { } session ? $"Phase: {session.AnalysisStage}" : "";

    private void InitializeCodeCommands()
    {
        RestartCommand = Command(RestartAsync, () => SelectedSession is { } session && activeJob is null
            && (session.AnalysisStage != AnalysisStage.Initial || session.JobId is not null));
        NextPhaseCommand = Command(() => RunAnalysisAsync(nextPhase: true),
            () => SelectedSession is { AnalysisStage: not AnalysisStage.Completed } && activeJob is null);
        ShowUnscannedCommand = Command(ShowUnscannedAsync, () => SelectedProgram is not null && SelectedSession?.AnalysisStage >= AnalysisStage.Scanned);
    }

    private void NotifyCodeCommands()
    {
        RestartCommand?.NotifyCanExecuteChanged();
        NextPhaseCommand?.NotifyCanExecuteChanged();
        ShowUnscannedCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(NextPhaseText));
        OnPropertyChanged(nameof(PhaseText));
        foreach (var document in factory.OpenDocuments.OfType<CodeDocument>()) document.NotifyCommands();
    }

    // Forms resets the programs, closes every document, clears diagnostics and reloads the project browser.
    private async Task RestartAsync()
    {
        var session = await client.GetSessionAsync((SelectedSession ?? throw new InvalidOperationException("Select a project.")).Id, token);
        session = await client.RestartAsync(new(session.Id, session.Revision), token);
        foreach (var document in factory.OpenDocuments.Where(document => document.SessionId == session.Id).ToArray())
            factory.CloseDockable(document);
        Diagnostics.Clear();
        await ApplyStateAsync(await client.GetStateAsync(token));
        ReplaceSelected(session);
        await LoadResultsAsync(session);
        factory.ShowTool("Project");
        Status = "Restarted the analysis; user edits are kept and reapplied by the next phases.";
        AppendActivity(Status);
    }

    // Forms' ScannedPageInteractor.ViewUnscannedBlocks.
    private Task ShowUnscannedAsync() => StartSearchAsync("Unscanned fragments", SearchView.Code, (session, program) => (offset, view) =>
        client.SearchMemoryAsync(new(session.Id, program.Id, "", offset, ExpectedRevision: session.Revision, Mode: SearchMode.Unscanned, View: view), token));

    private SessionInfo Latest(SourceDocument document) => Sessions.First(item => item.Id == document.SessionId);

    private async Task OpenCodeAsync(SessionInfo session, ProcedureInfo procedure, bool activate = true, bool newTab = false)
    {
        var program = session.Programs.FirstOrDefault(item => item.Id == procedure.ProgramId)
            ?? throw new InvalidOperationException("The procedure's program is no longer in the project.");
        var id = $"code-{session.Id:N}-{procedure.Id:N}";
        var existing = newTab ? null : factory.OpenDocuments.OfType<CodeDocument>().FirstOrDefault(item => item.Id == id);
        if (existing is { Reload: not null })
        {
            factory.AddDocument(existing, activate);
            return;
        }
        // A document restored from the saved layout is a placeholder that still has to be loaded.
        var document = existing ?? factory.AddDocument(new CodeDocument
        {
            Id = newTab ? $"{id}-{Guid.NewGuid():N}" : id, Title = procedure.Name, Text = "", Program = program, CanClose = true
        }, activate);
        document.OpenedProcedure = procedure;
        document.Title = procedure.Name;
        document.Descriptor = new("code", session.Id, program.Id, procedure.Id.ToString(), procedure.Name);
        WireCodeDocument(document, program);
        await LoadCodeViewAsync(document, session, procedure.Address);
    }

    private async Task OpenCodeAsync(SessionInfo session, Guid procedureId, bool activate = true)
    {
        var code = await client.GetProcedureCodeAsync(new(session.Id, procedureId, 0, 1, session.Revision), token);
        await OpenCodeAsync(session, code.Procedure, activate);
    }

    private async Task OpenGlobalsCodeAsync(SessionInfo session, ProgramInfo program, string segmentAddress, string segmentName, bool activate = true)
    {
        var id = $"globals-{session.Id:N}-{program.Id:N}-{segmentAddress}";
        var existing = factory.OpenDocuments.OfType<CodeDocument>().FirstOrDefault(item => item.Id == id);
        if (existing is { Reload: not null })
        {
            factory.AddDocument(existing, activate);
            return;
        }
        var document = existing ?? factory.AddDocument(new CodeDocument
        {
            Id = id, Title = $"{segmentName} globals", Text = "", Program = program, CanClose = true, SegmentAddress = segmentAddress
        }, activate);
        document.Descriptor = new("globals", session.Id, program.Id, segmentAddress, segmentName);
        WireCodeDocument(document, program);
        await LoadCodeViewAsync(document, session, segmentAddress);
    }

    private async Task LoadCodeViewAsync(CodeDocument document, SessionInfo session, string? address)
    {
        var program = document.Program;
        var segment = document.SegmentAddress;
        var info = await client.GetCodeViewAsync(new(session.Id, program.Id, segment, session.Revision), token);
        var revision = info.Revision;
        document.SessionId = session.Id;
        document.Revision = revision;
        document.Stage = info.Stage;
        document.SelectedListing = document.SelectedCode = document.ListingAnchor = document.CodeAnchor = -1;
        document.Listing = new VirtualCodeLines(info.ListingLines, (offset, count) =>
            client.GetCodeViewLinesAsync(new(session.Id, program.Id, CodePane.Listing, offset, count, segment, revision), token));
        document.Code = new VirtualCodeLines(info.CodeLines, (offset, count) =>
            client.GetCodeViewLinesAsync(new(session.Id, program.Id, CodePane.Code, offset, count, segment, revision), token));
        document.Reload = updated => ReloadCodeViewAsync(document, updated);
        if (address is not null)
            await NavigateCodeViewAsync(document, address, 0);
    }

    // The Forms UserNavigateToAddress: the listing shows the address at its top, the code pane follows and the
    // location is remembered for Back and Forward unless historyDelta is null.
    private async Task NavigateCodeViewAsync(CodeDocument document, string address, int? historyDelta)
    {
        var session = Latest(document);
        var position = await client.LocateInCodeViewAsync(new(session.Id, document.Program.Id, address, document.SegmentAddress, document.Revision), token);
        await ShowPositionAsync(document, position, selectListing: true);
        if (historyDelta is { } delta) document.CommitLocation(address, delta);
        else document.Address = address;
    }

    private static async Task ShowPositionAsync(CodeDocument document, CodeViewPosition position, bool selectListing)
    {
        ++document.SyncGeneration;
        if (document.Listing is VirtualCodeLines listing) await listing.EnsureAsync(position.ListingLine, position.ListingLine + VirtualCodeLines.PageSize);
        if (document.Code is VirtualCodeLines code) await code.EnsureAsync(position.CodeLine, position.CodeLine + VirtualCodeLines.PageSize);
        document.SetListingTop(position.ListingLine);
        document.SetCodeTop(position.CodeLine);
        if (selectListing)
        {
            document.ListingAnchor = -1;
            document.SelectedListing = position.ListingLine;
        }
        document.ProcedureId = position.ProcedureId;
        document.ProcedureName = position.ProcedureName;
    }

    // Forms synchronizes the panes on every scroll of either one (MixedCodeDataView/CodeView VScrollValueChanged).
    private async Task SyncCodeViewAsync(CodeDocument document, CodePane pane)
    {
        var generation = ++document.SyncGeneration;
        await Task.Delay(30, token);
        if (generation != document.SyncGeneration || token.IsCancellationRequested) return;
        try
        {
            var session = Latest(document);
            var line = pane == CodePane.Listing ? document.ListingTop : document.CodeTop;
            var position = await client.SyncCodeViewAsync(new(session.Id, document.Program.Id, pane, line, document.SegmentAddress, document.Revision), token);
            if (generation != document.SyncGeneration) return;
            if (pane == CodePane.Listing) document.SetCodeTop(position.CodeLine);
            else document.SetListingTop(position.ListingLine);
            document.ProcedureId = position.ProcedureId;
            document.ProcedureName = position.ProcedureName;
        }
        catch (Exception exception) when (exception is HostException or OperationCanceledException or InvalidOperationException) { }
    }

    private async Task ReloadCodeViewAsync(CodeDocument document, SessionInfo session)
    {
        var (listing, code, top) = (document.SelectedListing, document.SelectedCode, document.ListingTop);
        try
        {
            if (document.OpenedProcedure is { } opened)
            {
                document.OpenedProcedure = (await client.GetProcedureCodeAsync(new(session.Id, opened.Id, 0, 1, session.Revision), token)).Procedure;
                document.Title = document.OpenedProcedure.Name;
            }
            await LoadCodeViewAsync(document, session, null);
            var position = await client.SyncCodeViewAsync(new(session.Id, document.Program.Id, CodePane.Listing, top, document.SegmentAddress, document.Revision), token);
            await ShowPositionAsync(document, position, selectListing: false);
            if (listing >= 0 && listing < document.Listing.Count) document.SelectedListing = listing;
            if (code >= 0 && code < document.Code.Count)
            {
                if (document.Code is VirtualCodeLines lines) await lines.EnsureAsync(code, code);
                document.SelectedCode = code;
            }
            if (document.ShowGraph) await LoadGraphAsync(document);
        }
        catch (HostException exception) when (exception.Code is "UnknownProcedure" or "NotReady" or "InvalidAddress")
        {
            factory.CloseDockable(document);
        }
    }

    private static Guid? GraphProcedure(CodeDocument document) =>
        document.SelectedCodeLine?.ProcedureId ?? document.ProcedureId ?? document.OpenedProcedure?.Id;

    private async Task LoadGraphAsync(CodeDocument document)
    {
        if (GraphProcedure(document) is not { } procedure) return;
        var session = Latest(document);
        document.Graph = await client.GetFlowGraphAsync(new(session.Id, procedure, ExpectedRevision: document.Revision), token);
        document.SelectedNode = document.Graph.Nodes.FirstOrDefault();
        if (document.Graph.Truncated)
            Status = $"The control flow graph shows its first {document.Graph.Nodes.Count} blocks.";
    }

    private static IReadOnlyList<CodeLine> Range(IReadOnlyList<CodeLine> lines, int selected, int anchor)
    {
        if (selected < 0) return [];
        var (low, high) = anchor < 0 ? (selected, selected) : (Math.Min(anchor, selected), Math.Max(anchor, selected));
        return Enumerable.Range(low, Math.Min(high, lines.Count - 1) - low + 1).Select(index => lines[index]).ToArray();
    }

    // The Forms GetAnchorAddress: the declaration target under the selection of the active pane.
    private static string? AnchorAddress(CodeDocument document)
    {
        if (document.ActivePane == "listing")
            return document.SelectedListingLine?.Address;
        if (document.SelectedCodeLine is not { } line)
            return null;
        return line.Spans.FirstOrDefault(span => span.TargetKind == "procedure")?.Target ?? line.Address;
    }

    private static (Guid Procedure, string Block)? SelectedBlock(CodeDocument document)
    {
        if (document.ShowGraph)
            return document is { Graph: { } graph, SelectedNode: { } node } ? (graph.ProcedureId, node.Id) : null;
        if (document.ActivePane == "code" && document.SelectedCodeLine is { ProcedureId: { } procedure } line
            && line.Spans.FirstOrDefault(span => span.TargetKind == "block")?.Target is { } block)
            return (procedure, block);
        return null;
    }

    private void WireCodeDocument(CodeDocument document, ProgramInfo program)
    {
        IAsyncRelayCommand DocumentCommand(Func<Task> operation, Func<bool> enabled) =>
            new AsyncRelayCommand(() => ExecuteAsync(operation, busy: true), () => IsConnected && !IsBusy && enabled());
        bool IsProcedureView() => !document.IsGlobals;
        document.ListingScrolled = () => _ = SyncCodeViewAsync(document, CodePane.Listing);
        document.CodeScrolled = () => _ = SyncCodeViewAsync(document, CodePane.Code);
        document.GoCommand = DocumentCommand(() => NavigateCodeViewAsync(document, document.Address.Trim(), 0),
            () => !string.IsNullOrWhiteSpace(document.Address));
        document.BackCommand = DocumentCommand(() => NavigateCodeViewAsync(document, document.HistoryAddress(-1), -1), () => document.CanGoBack);
        document.ForwardCommand = DocumentCommand(() => NavigateCodeViewAsync(document, document.HistoryAddress(1), 1), () => document.CanGoForward);
        document.NavigateCommand = new AsyncRelayCommand<CodeSpan>(span => ExecuteAsync(() =>
            NavigateCodeViewAsync(document, span?.Target ?? throw new InvalidOperationException("The span has no target."), 0), busy: true),
            span => IsConnected && !IsBusy && span?.Target is not null);
        document.NodeCommand = new AsyncRelayCommand<FlowGraphNode>(node => ExecuteAsync(() =>
            NavigateCodeViewAsync(document, (node ?? throw new InvalidOperationException("Select a block.")).Address, 0), busy: true),
            node => IsConnected && !IsBusy && node is not null);
        document.ActivateListingCommand = new RelayCommand(() => document.ActivePane = "listing");
        document.ActivateCodeCommand = new RelayCommand(() => document.ActivePane = "code");
        document.ViewCodeCommand = DocumentCommand(() => { document.ShowGraph = false; return Task.CompletedTask; }, () => document.ShowGraph);
        document.ViewGraphCommand = DocumentCommand(async () =>
        {
            await LoadGraphAsync(document);
            document.ShowGraph = true;
        }, () => IsProcedureView() && !document.ShowGraph && GraphProcedure(document) is not null);
        document.ZoomInCommand = new RelayCommand(() => document.Zoom = Math.Min(5, document.Zoom * 1.2));
        document.ZoomOutCommand = new RelayCommand(() => document.Zoom = Math.Max(0.1, document.Zoom / 1.2));
        document.ZoomResetCommand = new RelayCommand(() => document.Zoom = 1);
        document.CopyCommand = DocumentCommand(() =>
        {
            var lines = document.ActivePane == "listing"
                ? Range(document.Listing, document.SelectedListing, document.ListingAnchor)
                : Range(document.Code, document.SelectedCode, document.CodeAnchor);
            return Dialogs.SetClipboardTextAsync(string.Join(Environment.NewLine, lines.Select(CodeViewControl.TextOf)));
        }, () => dialogs is not null && (document.ActivePane == "listing" ? document.SelectedListing : document.SelectedCode) >= 0);
        document.OpenInNewTabCommand = DocumentCommand(async () =>
        {
            var session = Latest(document);
            var declaration = await client.GetDeclarationAsync(new(session.Id, program.Id, AnchorAddress(document)!), token);
            var procedure = declaration.IsProcedure ? await FindProcedureAtAsync(session, program, declaration.Address) : null;
            await OpenCodeAsync(session, procedure ?? throw new InvalidOperationException($"No procedure starts at {declaration.Address}."), newTab: true);
        }, () => IsProcedureView() && AnchorAddress(document) is not null);
        document.EditDeclarationCommand = DocumentCommand(async () =>
        {
            var session = await client.GetSessionAsync(document.SessionId, token);
            var declaration = await client.GetDeclarationAsync(new(session.Id, program.Id, AnchorAddress(document)!), token);
            var text = await Dialogs.EditDeclarationAsync(declaration.Hint, declaration.Text,
                value => client.CheckDeclarationAsync(new(session.Id, program.Id, declaration.Address, value), token));
            if (text is null || text.Trim() == (declaration.Text ?? "")) return;
            await client.SetDeclarationAsync(new(session.Id, program.Id, declaration.Address, text, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Changed the declaration at {declaration.Address}.";
            AppendActivity(Status);
        }, () => dialogs is not null && IsProcedureView() && AnchorAddress(document) is not null);
        document.EditCommentCommand = DocumentCommand(async () =>
        {
            var session = await client.GetSessionAsync(document.SessionId, token);
            var comment = await client.GetCommentAsync(new(session.Id, program.Id, document.SelectedListingLine!.Address!), token);
            var text = await Dialogs.EditCommentAsync($"Enter comment at the address {comment.Address}", comment.Text);
            if (text is null || text.Trim() == (comment.Text ?? "")) return;
            await client.SetCommentAsync(new(session.Id, program.Id, comment.Address, text, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Changed the comment at {comment.Address}; decompiled code shows it after the analysis is restarted.";
            AppendActivity(Status);
        }, () => dialogs is not null && IsProcedureView() && document.ActivePane == "listing" && document.SelectedListingLine?.Address is not null);
        document.EditLabelCommand = DocumentCommand(async () =>
        {
            var session = await client.GetSessionAsync(document.SessionId, token);
            var (procedure, block) = SelectedBlock(document)!.Value;
            var current = document.ShowGraph ? document.SelectedNode?.Name ?? block
                : document.SelectedCodeLine?.Spans.First(span => span.TargetKind == "block").Text ?? block;
            var label = await Dialogs.PromptAsync("Block label", $"Label of block {block} (empty restores its name)", current);
            if (label is null || label.Trim() == current) return;
            await client.SetBlockLabelAsync(new(session.Id, procedure, block, label, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Renamed block {block}.";
            AppendActivity(Status);
        }, () => dialogs is not null && IsProcedureView() && SelectedBlock(document) is not null);
        document.TextEncodingCommand = DocumentCommand(async () =>
        {
            var encodings = await client.GetTextEncodingsAsync(token);
            var properties = await client.GetProgramPropertiesAsync(new(document.SessionId, program.Id), token);
            var name = await Dialogs.ChooseAsync("Text encoding", "Encoding used for text in memory views and output",
                encodings.Select(item => (item.Name, $"{item.DisplayName} - {item.Name}")).ToArray(), properties.TextEncoding);
            if (name is null) return;
            var session = await client.GetSessionAsync(document.SessionId, token);
            await client.SetTextEncodingAsync(new(session.Id, program.Id, name, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
        }, () => dialogs is not null);
    }
}
