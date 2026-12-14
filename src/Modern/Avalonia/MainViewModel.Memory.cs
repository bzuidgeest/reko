using System.Text;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed partial class MainViewModel
{
    private const int MemoryPageSize = 1024;
    private const int VisualizedBytes = 4096;
    private Protocol.ProcedureFilter procedureBaseFilter = Protocol.ProcedureFilter.All;
    private ProcedureSort procedureSort = ProcedureSort.Address;
    private bool procedureDescending;
    private IReadOnlyList<VisualizerInfo>? visualizers;

    public IReadOnlyList<Protocol.ProcedureFilter> ProcedureFilters { get; } = Enum.GetValues<Protocol.ProcedureFilter>();
    public Protocol.ProcedureFilter ProcedureBaseFilter
    {
        get => procedureBaseFilter;
        set { if (SetProperty(ref procedureBaseFilter, value)) RestartProcedureQuery(); }
    }
    public ProcedureSort ProcedureSortBy => procedureSort;
    public bool ProcedureDescending => procedureDescending;
    public IRelayCommand<string> SortProceduresCommand { get; private set; } = null!;
    public IAsyncRelayCommand DebugTraceCommand { get; private set; } = null!;
    public IAsyncRelayCommand EditProcedureCommand { get; private set; } = null!;

    private void InitializeMemoryCommands()
    {
        SortProceduresCommand = new RelayCommand<string>(column =>
        {
            var sort = Enum.Parse<ProcedureSort>(column ?? throw new InvalidOperationException("Choose a column."));
            procedureDescending = sort == procedureSort && !procedureDescending;
            procedureSort = sort;
            OnPropertyChanged(nameof(ProcedureSortBy));
            OnPropertyChanged(nameof(ProcedureDescending));
            RestartProcedureQuery();
        });
        DebugTraceCommand = Command(ToggleDebugTraceAsync, () => HasProcedure);
        EditProcedureCommand = Command(() => EditProcedureWithDialogAsync(
            SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.")), () => HasProcedure && dialogs is not null);
    }

    private ProcedureRequest ProcedurePageRequest(SessionInfo session, int offset, string? filter) =>
        new(session.Id, offset, ExpectedRevision: session.Revision, Filter: filter, BaseFilter: procedureBaseFilter,
            SortBy: procedureSort, Descending: procedureDescending);

    private void RestartProcedureQuery()
    {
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

    private async Task ToggleDebugTraceAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        session = await client.GetSessionAsync(session.Id, token);
        await client.SetDebugTraceAsync(new(session.Id, procedure.Id, !procedure.DebugTrace, session.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"{(procedure.DebugTrace ? "Stopped" : "Started")} tracing the decompilation of {procedure.Name}; it applies when the project is analyzed again.";
        AppendActivity(Status);
    }

    private async Task EditProcedureWithDialogAsync(ProcedureInfo procedure)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var user = await client.GetProcedureUserAsync(new(session.Id, procedure.Id), token);
        var edit = await Dialogs.EditProcedureAsync(user,
            signature => client.CheckSignatureAsync(new(session.Id, procedure.ProgramId, signature), token));
        if (edit is null) return;
        await client.EditProcedureAsync(new(session.Id, procedure.Id, edit.Name, edit.Signature, edit.Decompile, edit.Allocator,
            edit.Terminates, edit.IsAlloca, edit.VarargsParser, user.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Updated procedure {edit.Name}.";
        AppendActivity(Status);
    }

    private async Task<ProcedureInfo?> FindProcedureAtAsync(SessionInfo session, ProgramInfo program, string address)
    {
        var page = await client.GetProceduresAsync(new ProcedureRequest(session.Id, Filter: address), token);
        return page.Items.FirstOrDefault(item => item.ProgramId == program.Id && item.Address == address);
    }

    private async Task LoadMemoryAsync(SessionInfo session, ProgramInfo program, string current, bool activate = true, long offset = 0)
    {
        var existing = factory.OpenDocuments.OfType<MemoryDocument>()
            .FirstOrDefault(document => document.SessionId == session.Id && document.Program.Id == program.Id);
        var regions = await client.GetMemoryMapAsync(session.Id, program.Id, token);
        var properties = await client.GetProgramPropertiesAsync(new(session.Id, program.Id), token);
        visualizers ??= await client.GetVisualizersAsync(token);
        var document = existing ?? factory.AddDocument(new MemoryDocument
        {
            Id = $"memory-{session.Id}-{program.Id}", Title = $"Memory View - {program.Name}",
            Text = "", Program = program, CanClose = true
        }, activate);
        var initializing = document.SelectCommand is null;
        document.SessionId = session.Id;
        document.Regions.Clear();
        foreach (var region in regions) document.Regions.Add(region);
        document.Architectures = properties.Architectures ?? [program.Architecture];
        document.Visualizers = visualizers;
        if (initializing)
        {
            document.BytesPerCell = Math.Max(1, (regions.Sum(region => region.Length) + 2047) / 2048);
            document.SelectedArchitecture = program.Architecture;
            document.SelectedVisualizer = visualizers.FirstOrDefault();
            WireMemoryDocument(document, program);
        }
        await NavigateMemoryAsync(document, program, current, offset);
        document.Descriptor = new("memory", session.Id, program.Id, document.Address);
        if (activate) factory.SetActiveDockable(document);
        NotifyCommands();
    }

    private SessionInfo Latest(MemoryDocument document) => Sessions.First(item => item.Id == document.SessionId);

    private async Task NavigateMemoryAsync(MemoryDocument document, ProgramInfo program, string target, long offset = 0, int delta = 0)
    {
        var session = Latest(document);
        var memory = await client.ReadMemoryAsync(new(session.Id, program.Id, target, MemoryPageSize, session.Revision, offset), token);
        var instructions = await ReadInstructionsAsync(document, program, memory.Address);
        var map = await client.GetImageMapAsync(new(session.Id, program.Id, document.BytesPerCell, Mark: memory.Address), token);
        var visualization = document.SelectedVisualizer is { } visualizer
            ? await client.VisualizeAsync(new(session.Id, program.Id, visualizer.Id, memory.Address, VisualizedBytes), token)
            : null;
        document.Text = FormatMemory(memory);
        document.Bytes = memory.Bytes;
        document.Rows = memory.Rows ?? throw new InvalidOperationException("The host did not provide memory row addresses.");
        document.Labels = memory.Labels ?? [];
        document.NextAddress = memory.NextAddress;
        document.PreviousAddress = memory.PreviousAddress;
        document.Revision = memory.Revision;
        document.SelectRange(0, 0);
        SetInstructions(document, instructions);
        document.ImageMap = map;
        document.Visualization = visualization;
        document.CommitLocation(memory.Address, delta);
        document.Descriptor = new("memory", session.Id, program.Id, memory.Address);
        Status = $"{program.Name}  |  {memory.Address}  |  {memory.Bytes.Length:N0} bytes";
    }

    private Task<DisassemblyPage> ReadInstructionsAsync(MemoryDocument document, ProgramInfo program, string address)
    {
        var session = Latest(document);
        return client.GetDisassemblyAsync(new(session.Id, program.Id, address, 64, session.Revision,
            document.SelectedArchitecture == program.Architecture ? null : document.SelectedArchitecture,
            document.PcRelative, document.Canonical), token);
    }

    private static void SetInstructions(MemoryDocument document, DisassemblyPage page)
    {
        var selected = document.SelectedInstruction?.Address;
        document.Instructions.Clear();
        foreach (var instruction in page.Items) document.Instructions.Add(instruction);
        document.SelectedInstruction = page.Items.FirstOrDefault(item => item.Address == selected);
        document.Disassembly = FormatDisassembly(page);
    }

    private async Task EditJumpTableAsync(SessionInfo session, ProgramInfo program, string address, DiagnosticTarget? hint = null)
    {
        var info = await client.GetJumpTableAsync(new(session.Id, program.Id, address), token);
        var edit = await Dialogs.EditJumpTableAsync(info, hint, (table, size, count, basis) =>
            client.PreviewJumpTableAsync(new(session.Id, program.Id, address, table, size, count, basis, info.Revision), token));
        if (edit is null) return;
        await client.SetJumpTableAsync(new(session.Id, program.Id, address, edit.Table, info.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Updated jump table for {address}." +
            (session.AnalysisStage == AnalysisStage.Initial ? "" : " Restart analysis to rescan this jump.");
        AppendActivity(Status);
    }

    private void WireMemoryDocument(MemoryDocument document, ProgramInfo program)
    {
        bool HasSelection() => document.SelectionStartAddress is not null;
        IAsyncRelayCommand Selected(Func<Task> operation, Func<bool>? enabled = null) =>
            Command(operation, () => HasSelection() && (enabled?.Invoke() ?? true));
        string Start() => document.SelectionStartAddress ?? throw new InvalidOperationException("Select memory first.");
        document.Reload = updated => NavigateMemoryAsync(document, program, document.HistoryAddress(0));
        document.GoCommand = Command(() => NavigateMemoryAsync(document, program, document.Address), () => !string.IsNullOrWhiteSpace(document.Address));
        document.BackCommand = Command(() => NavigateMemoryAsync(document, program, document.HistoryAddress(-1), delta: -1), () => document.CanGoBack);
        document.ForwardCommand = Command(() => NavigateMemoryAsync(document, program, document.HistoryAddress(1), delta: 1), () => document.CanGoForward);
        document.NextPageCommand = Command(() => NavigateMemoryAsync(document, program,
            document.NextAddress ?? throw new InvalidOperationException("No more memory.")), () => document.NextAddress is not null);
        document.PreviousPageCommand = Command(() => NavigateMemoryAsync(document, program,
            document.PreviousAddress ?? throw new InvalidOperationException("This is the start of the segment.")), () => document.PreviousAddress is not null);
        document.NavigateRegionCommand = new AsyncRelayCommand<MemoryRegionInfo>(region =>
            ExecuteAsync(() => NavigateMemoryAsync(document, program, region?.Address ?? throw new InvalidOperationException("Select a segment.")), busy: true),
            region => region is not null && IsConnected && !IsBusy);
        document.MapNavigateCommand = new AsyncRelayCommand<MemoryTarget>(target =>
            ExecuteAsync(() => NavigateMemoryAsync(document, program, target!.Address, target.Offset), busy: true),
            target => target is not null && IsConnected && !IsBusy);
        document.ZoomInCommand = new RelayCommand(() => _ = ExecuteAsync(() => ZoomAsync(document, program, 0.5)));
        document.ZoomOutCommand = new RelayCommand(() => _ = ExecuteAsync(() => ZoomAsync(document, program, 2)));
        document.OptionsChanged = () =>
        {
            if (document.Rows.Count > 0) _ = ExecuteAsync(() => NavigateMemoryAsync(document, program, document.HistoryAddress(0)));
        };
        document.SelectCommand = Command(async () =>
        {
            if (document.SelectionEndAddress is { } caret)
            {
                SetInstructions(document, await ReadInstructionsAsync(document, program, document.AddressAt(document.SelectionEnd)!));
                Address = caret;
                Status = document.SelectionSummary;
            }
            NotifyCommands();
        }, () => true);
        document.CopyCommand = Selected(async () =>
        {
            var session = Latest(document);
            var text = await client.DumpMemoryAsync(new(session.Id, program.Id, Start(), document.SelectionEndAddress!), token);
            await Dialogs.SetClipboardTextAsync(text.Text);
            Status = $"Copied {document.SelectionLength} bytes.";
        }, () => dialogs is not null);
        document.GoToPointerCommand = Selected(async () =>
        {
            var session = Latest(document);
            var target = await client.ReadPointerAsync(new(session.Id, program.Id, Start()), token);
            await NavigateMemoryAsync(document, program, target);
        });
        document.MarkTypeCommand = Selected(async () =>
        {
            var type = await Dialogs.MarkTypeAsync($"Hungarian type at {Start()} (i32, pch, ab). Arrays span the selection.",
                value => client.CheckTypeAsync(value, token));
            if (string.IsNullOrWhiteSpace(type)) return;
            var session = await client.GetSessionAsync(document.SessionId, token);
            var item = await client.MarkTypeAsync(new(session.Id, program.Id, Start(),
                document.SelectionLength > 1 ? document.SelectionEndAddress : null, type, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            await NavigateMemoryAsync(document, program, document.HistoryAddress(0));
            Status = $"Marked {item.Address} as {item.Type} ({item.Size} bytes).";
            AppendActivity(Status);
        }, () => dialogs is not null);
        document.MarkProcedureCommand = Selected(async () =>
        {
            var session = await client.GetSessionAsync(document.SessionId, token);
            await client.MarkProcedureAsync(new(session.Id, program.Id, Start(), document.SelectedArchitecture, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Marked a procedure at {Start()}.";
            AppendActivity(Status);
        }, () => Latest(document).AnalysisStage < AnalysisStage.Analyzed);
        document.EditProcedureCommand = Selected(async () =>
        {
            var procedure = await FindProcedureAtAsync(Latest(document), program, Start())
                ?? throw new InvalidOperationException($"No procedure starts at {Start()}.");
            await EditProcedureWithDialogAsync(procedure);
        }, () => dialogs is not null && document.Labels.Any(label => label.Address == document.SelectionStartAddress));
        document.FindReferencesCommand = Selected(async () =>
        {
            Address = Start();
            SelectedProgram = program;
            await FindReferencesAsync();
        });
        document.FindPatternCommand = Selected(async () =>
        {
            var low = Math.Min(document.SelectionStart, document.SelectionEnd);
            var bytes = document.Bytes.Skip(low).Take(document.SelectionLength);
            var pattern = await Dialogs.PromptAsync("Find pattern", "Byte pattern (hexadecimal bytes, ? wildcards, * and +)",
                string.Join(" ", bytes.Select(value => value.ToString("X2"))));
            if (string.IsNullOrWhiteSpace(pattern)) return;
            SelectedProgram = program;
            var query = pattern.Trim();
            await StartSearchAsync($"Pattern {query}", SearchView.Data, (session, target) => (offset, view) =>
                client.SearchMemoryAsync(new(session.Id, target.Id, query, offset, ExpectedRevision: session.Revision,
                    Mode: SearchMode.Pattern, View: view), token));
        });
        document.TextEncodingCommand = Command(async () =>
        {
            var encodings = await client.GetTextEncodingsAsync(token);
            var properties = await client.GetProgramPropertiesAsync(new(Latest(document).Id, program.Id), token);
            var name = await Dialogs.ChooseAsync("Text encoding", "Encoding used for text in memory views and output",
                encodings.Select(item => (item.Name, $"{item.DisplayName} - {item.Name}")).ToArray(), properties.TextEncoding);
            if (name is null) return;
            var session = await client.GetSessionAsync(document.SessionId, token);
            await client.SetTextEncodingAsync(new(session.Id, program.Id, name, session.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            await NavigateMemoryAsync(document, program, document.HistoryAddress(0));
        }, () => dialogs is not null);
        bool HasInstruction() => document.SelectedInstruction is not null;
        document.CopyInstructionCommand = Command(() => Dialogs.SetClipboardTextAsync(string.Join(Environment.NewLine,
            document.Instructions.SkipWhile(item => item != document.SelectedInstruction).Take(1)
                .Select(FormatInstruction))),
            () => HasInstruction() && dialogs is not null);
        document.EditAnnotationCommand = Command(async () =>
        {
            var session = Latest(document);
            var annotation = await client.GetCommentAsync(new(session.Id, program.Id, document.SelectedInstruction!.Address), token);
            var text = await Dialogs.EditCommentAsync($"Edit annotation at {annotation.Address}", annotation.Text);
            if (text is null || text.Trim() == (annotation.Text ?? "")) return;
            await client.SetCommentAsync(new(session.Id, program.Id, annotation.Address, text, annotation.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Updated annotation at {annotation.Address}.";
            AppendActivity(Status);
        }, () => HasInstruction() && dialogs is not null);
        document.JumpTableCommand = Command(() => EditJumpTableAsync(Latest(document), program, document.SelectedInstruction!.Address),
            () => document.SelectedInstruction?.IsIndirectJump == true && dialogs is not null);
        document.InstructionRegistersCommand = Command(async () =>
        {
            var instruction = document.SelectedInstruction!;
            var session = Latest(document);
            var values = await client.GetInstructionRegisterValuesAsync(new(session.Id, program.Id, instruction.Address), token);
            var edited = await Dialogs.EditRegisterValuesAsync($"at {instruction.Address}",
                new RegisterValues(Guid.Empty, values.Values, values.Registers, values.Revision));
            if (edited is null) return;
            await client.SetInstructionRegisterValuesAsync(new(session.Id, program.Id, instruction.Address, edited, values.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Saved {edited.Count} register value(s) at {instruction.Address}.";
            AppendActivity(Status);
        }, () => HasInstruction() && dialogs is not null);
        document.CallSiteCommand = Command(async () =>
        {
            var instruction = document.SelectedInstruction!;
            var session = Latest(document);
            var site = await client.GetCallSiteAsync(new(session.Id, program.Id, instruction.Address), token);
            var noReturn = await Dialogs.AskFlagAsync($"Call site {instruction.Address}", "This call never returns to caller", site.NoReturn);
            if (noReturn is not { } value) return;
            await client.SetCallSiteAsync(new(session.Id, program.Id, instruction.Address, value, site.Revision), token);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Updated call site {instruction.Address}.";
            AppendActivity(Status);
        }, () => document.SelectedInstruction?.IsCall == true && dialogs is not null);
        document.FollowCommand = new AsyncRelayCommand<InstructionPart>(part =>
            ExecuteAsync(() => NavigateMemoryAsync(document, program, part!.Target!), busy: true),
            part => part?.Target is not null && IsConnected && !IsBusy);
        document.OpenTargetInNewWindowCommand = Command(() => LoadDisassemblyAsync(Latest(document), program,
            document.SelectedInstruction!.Parts!.First(part => part.Target is not null).Target!),
            () => document.SelectedInstruction?.Parts?.Any(part => part.Target is not null) == true);
        document.InstructionChanged = () =>
        {
            document.CopyInstructionCommand?.NotifyCanExecuteChanged();
            document.EditAnnotationCommand?.NotifyCanExecuteChanged();
            document.JumpTableCommand?.NotifyCanExecuteChanged();
            document.InstructionRegistersCommand?.NotifyCanExecuteChanged();
            document.CallSiteCommand?.NotifyCanExecuteChanged();
            document.OpenTargetInNewWindowCommand?.NotifyCanExecuteChanged();
        };
    }

    private async Task ZoomAsync(MemoryDocument document, ProgramInfo program, double factor)
    {
        var bytesPerCell = Math.Max(1, (long) (document.BytesPerCell * factor));
        var session = Latest(document);
        try
        {
            document.ImageMap = await client.GetImageMapAsync(new(session.Id, program.Id, bytesPerCell, Mark: document.HistoryAddress(0)), token);
            document.BytesPerCell = bytesPerCell;
        }
        catch (HostException exception) when (exception.Code == "ZoomTooFine")
        {
            Status = "The image map cannot zoom in further.";
        }
    }
}
