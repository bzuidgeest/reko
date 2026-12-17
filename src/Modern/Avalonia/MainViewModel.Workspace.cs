using System.ComponentModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed partial class MainViewModel
{
    private bool layoutRestored;

    public IAsyncRelayCommand SaveProjectAsCommand { get; private set; } = null!;
    public IAsyncRelayCommand CloseProjectCommand { get; private set; } = null!;
    public IAsyncRelayCommand NewScriptCommand { get; private set; } = null!;
    public IAsyncRelayCommand OpenAssemblerCommand { get; private set; } = null!;
    public IAsyncRelayCommand AboutCommand { get; private set; } = null!;
    public IAsyncRelayCommand EditProgramPropertiesCommand { get; private set; } = null!;
    public IAsyncRelayCommand StructuresCommand { get; private set; } = null!;
    public IAsyncRelayCommand EditSegmentCommand { get; private set; } = null!;
    public IAsyncRelayCommand CreateSegmentCommand { get; private set; } = null!;
    public IAsyncRelayCommand LoadSymbolsCommand { get; private set; } = null!;
    public IAsyncRelayCommand FindReferencesCommand { get; private set; } = null!;
    public IAsyncRelayCommand ShowCallHierarchyCommand { get; private set; } = null!;
    public IAsyncRelayCommand RenameDialogCommand { get; private set; } = null!;
    public IAsyncRelayCommand EditSignatureDialogCommand { get; private set; } = null!;
    public IAsyncRelayCommand RegisterValuesCommand { get; private set; } = null!;
    public IRelayCommand<string> ArrangeDocumentsCommand { get; private set; } = null!;

    public string WindowTitle => SelectedSession is { } session
        ? $"{Path.GetFileName(session.ProjectPath ?? session.InputPath)} - Reko Decompiler"
        : "Reko Decompiler";

    private bool HasProcedure => SelectedProcedure is not null && SelectedSession?.AnalysisStage >= AnalysisStage.Scanned;
    private bool IsCompleted => SelectedSession?.AnalysisStage == AnalysisStage.Completed;

    private void InitializeWorkspaceCommands()
    {
        SaveProjectAsCommand = Command(() => SaveAsync(forceChoose: true),
            () => SelectedSession is not null && chooseProjectPath is not null);
        CloseProjectCommand = Command(CloseProjectAsync, () => SelectedSession is not null);
        NewScriptCommand = Command(NewScriptAsync, () => CanEditScripts() && dialogs is not null);
        OpenAssemblerCommand = Command(OpenAssemblerAsync, () => dialogs is not null);
        AboutCommand = Command(async () => await (dialogs ?? throw new InvalidOperationException("No dialogs are configured."))
            .ShowAboutAsync(await client.GetHostInfoAsync(token)), () => dialogs is not null);
        EditProgramPropertiesCommand = Command(EditProgramPropertiesAsync, () => SelectedProgram is not null && dialogs is not null && CanEditScripts());
        StructuresCommand = Command(() => Dialogs.EditStructureAsync(draft => client.PreviewStructureAsync(draft, token)),
            () => SelectedProgram is not null && dialogs is not null);
        EditSegmentCommand = Command(async () => await Dialogs.EditSegmentAsync((MemoryRegionInfo) SelectedProjectNode!.Item!,
            SelectedProgram!.Architecture, await client.GetFormatsAsync(token)),
            () => SelectedProgram is not null && dialogs is not null && SelectedProjectNode is { Kind: "Segment", Item: MemoryRegionInfo });
        CreateSegmentCommand = Command(async () => await Dialogs.EditSegmentAsync(null, SelectedProgram!.Architecture,
            await client.GetFormatsAsync(token)), () => SelectedProgram is not null && dialogs is not null);
        LoadSymbolsCommand = Command(LoadSymbolsAsync, () => SelectedProgram is not null && dialogs is not null);
        FindReferencesCommand = Command(FindReferencesAsync, () => SelectedProgram is not null && !string.IsNullOrWhiteSpace(Address));
        InitializeCallHierarchy();
        RenameDialogCommand = Command(RenameWithDialogAsync, () => SelectedProcedure is not null && IsCompleted && dialogs is not null);
        EditSignatureDialogCommand = Command(EditSignatureWithDialogAsync, () => SelectedProcedure is not null && IsCompleted && dialogs is not null);
        RegisterValuesCommand = Command(EditRegisterValuesAsync, () => HasProcedure && dialogs is not null);
        InitializeMemoryCommands();
        ArrangeDocumentsCommand = new RelayCommand<string>(
            arrangement => factory.ArrangeDocuments(Layout, arrangement ?? throw new InvalidOperationException("Choose an arrangement.")));
    }

    private void NotifyWorkspaceCommands()
    {
        foreach (var command in new[] { SaveProjectAsCommand, CloseProjectCommand, NewScriptCommand, OpenAssemblerCommand, AboutCommand,
            EditProgramPropertiesCommand, LoadSymbolsCommand, StructuresCommand, EditSegmentCommand, CreateSegmentCommand, FindReferencesCommand, ShowCallHierarchyCommand,
            CallBackCommand, CallForwardCommand, OpenFocusedCallCommand, Callers.NavigateCommand, Callers.MoreCommand,
            Callees.NavigateCommand, Callees.MoreCommand, RenameDialogCommand,
            EditSignatureDialogCommand, RegisterValuesCommand, DebugTraceCommand, EditProcedureCommand })
            command?.NotifyCanExecuteChanged();
        foreach (var document in factory.OpenDocuments.OfType<TextFileDocument>())
            document.SaveCommand?.NotifyCanExecuteChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(SelectedSession))
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(WindowTitle)));
    }

    private IWorkspaceDialogs Dialogs => dialogs ?? throw new InvalidOperationException("No dialogs are configured.");

    private async Task<bool> SaveAsync(bool forceChoose)
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        string? path = null;
        if (forceChoose || session.ProjectPath is null)
        {
            path = await (chooseProjectPath ?? throw new InvalidOperationException("No project save dialog is configured."))(
                Path.ChangeExtension(Path.GetFileName(session.ProjectPath ?? session.InputPath), ".dcproject"));
            if (path is null) return false;
        }
        session = await client.GetSessionAsync(session.Id, token);
        var saved = await client.SaveProjectAsync(new(session.Id, path, session.Revision), token);
        Status = $"Saved project: {saved.Path}";
        AppendActivity(Status);
        RememberRecent(new(saved.Path));
        await ApplyStateAsync(await client.GetStateAsync(token));
        return true;
    }

    private async Task CloseProjectAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        if (dialogs is not null)
        {
            var answer = await dialogs.ConfirmAsync("Close project", "Do you want to save any changes made to the decompiler project?");
            if (answer == ConfirmResult.Cancel) return;
            if (answer == ConfirmResult.Yes && !await SaveAsync(forceChoose: false)) return;
        }
        session = await client.GetSessionAsync(session.Id, token);
        await client.CloseSessionAsync(new(session.Id, session.Revision), token);
        foreach (var document in factory.OpenDocuments.Where(document => document.SessionId == session.Id && document.CanClose))
            factory.CloseDockable(document);
        SelectedProjectNode = null;
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Closed {Path.GetFileName(session.ProjectPath ?? session.InputPath)}.";
        AppendActivity(Status);
    }

    private async Task NewScriptAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var path = await Dialogs.ChooseSaveFileAsync("New script file", "py", "new_script.py");
        if (path is null) return;
        var updated = await client.CreateScriptAsync(new(session.Id, path, session.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Created script {Path.GetFileName(path)}.";
        AppendActivity(Status);
        await OpenProjectFileAsync(updated, path);
    }

    private async Task OpenAssemblerAsync()
    {
        var choice = await Dialogs.ChooseAssemblerFileAsync(await client.GetAssemblersAsync(token));
        if (choice is not { } selected) return;
        await OpenInputAsync(new(selected.Path, Assembler: selected.Architecture,
            AssemblerLoadAddress: string.IsNullOrWhiteSpace(selected.LoadAddress) ? null : selected.LoadAddress));
    }

    private async Task EditProgramPropertiesAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var properties = await client.GetProgramPropertiesAsync(new(session.Id, program.Id), token);
        var edit = await Dialogs.EditProgramPropertiesAsync(properties, editable: session.JobId is null);
        if (edit is null) return;
        if (session.JobId is null)
            await client.SetProgramPropertiesAsync(new(session.Id, program.Id, edit.Platform, edit.OutputFilePolicy,
                edit.Heuristics, edit.OnLoadScriptEnabled, edit.OnLoadScript, properties.Revision,
                edit.ProcessorOptions, edit.PlatformOptions, edit.AssemblyOutput), token);
        else
        {
            if (properties.OnLoadScriptEnabled == edit.OnLoadScriptEnabled && properties.OnLoadScript == edit.OnLoadScript) return;
            await client.SetOnLoadScriptAsync(new(session.Id, program.Id, edit.OnLoadScriptEnabled, edit.OnLoadScript, properties.Revision), token);
        }
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Updated properties of {program.Name}.";
        AppendActivity(Status);
    }

    private async Task LoadSymbolsAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var program = SelectedProgram ?? throw new InvalidOperationException("Select a program.");
        var selection = await Dialogs.SelectSymbolsAsync(await client.GetSymbolSourcesAsync(token),
            file => client.GetSymbolClassesAsync(new(file), token));
        if (selection is null) return;
        await LoadSymbolsDocumentAsync(session, program, selection.Path, selection.Provider);
    }

    private async Task LoadSymbolsDocumentAsync(SessionInfo session, ProgramInfo program, string path,
        SymbolProvider? provider, bool activate = true)
    {
        var symbols = await client.LoadSymbolsAsync(new(session.Id, program.Id, path, provider), token);
        var text = new StringBuilder($"Symbols from {symbols.Path} ({symbols.Source}): {symbols.Total:N0}{Environment.NewLine}{Environment.NewLine}");
        foreach (var symbol in symbols.Items)
            text.AppendLine($"{symbol.Address,-20} {symbol.Type,-12} {symbol.Name}");
        if (symbols.Total > symbols.Items.Count)
            text.AppendLine($"... {symbols.Total - symbols.Items.Count:N0} more symbols not shown.");
        var document = factory.AddSource($"symbols-{session.Id:N}-{program.Id:N}-{path}-{provider?.Assembly}-{provider?.Name}", $"Symbols - {Path.GetFileName(path)}",
            text.ToString(), activate);
        document.SessionId = session.Id;
        document.Revision = session.Revision;
        document.Descriptor = new("symbols", session.Id, program.Id, path, JsonSerializer.Serialize(provider));
    }

    private Task FindReferencesAsync() => StartReferencesAsync([Address]);

    private async Task RenameWithDialogAsync()
    {
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        var name = await Dialogs.PromptAsync("Rename procedure", "Procedure name", procedure.Name);
        if (string.IsNullOrWhiteSpace(name) || name == procedure.Name) return;
        RenameText = name;
        await RenameAsync();
    }

    private async Task EditSignatureWithDialogAsync()
    {
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        var signature = await Dialogs.PromptAsync("Edit signature", "C function declaration", procedure.Signature ?? "");
        if (string.IsNullOrWhiteSpace(signature)) return;
        SignatureText = signature;
        await EditSignatureAsync();
    }

    private async Task EditRegisterValuesAsync()
    {
        var session = SelectedSession ?? throw new InvalidOperationException("Select a project.");
        var procedure = SelectedProcedure ?? throw new InvalidOperationException("Select a procedure.");
        var values = await client.GetRegisterValuesAsync(new(session.Id, procedure.Id), token);
        var edited = await Dialogs.EditRegisterValuesAsync($"for {procedure.Name}", values);
        if (edited is null) return;
        await client.SetRegisterValuesAsync(new(session.Id, procedure.Id, edited, values.Revision), token);
        await ApplyStateAsync(await client.GetStateAsync(token));
        Status = $"Saved {edited.Count} assumed register value(s) for {procedure.Name}; they apply when the project is analyzed again.";
        AppendActivity(Status);
    }

    private async Task OpenProjectFileAsync(SessionInfo session, string path, bool activate = true, int? line = null)
    {
        var file = await client.ReadProjectFileAsync(new(session.Id, path), token);
        var details = await client.GetProjectDetailsAsync(session.Id, token);
        var isScript = details.ScriptFiles.Contains(path);
        var document = factory.AddDocument(new TextFileDocument
        {
            Id = $"file-{session.Id:N}-{path}", Title = Path.GetFileName(path), Text = file.Text, Path = path, CanClose = true
        }, activate);
        if (!document.IsDirty || document.Revision == 0)
        {
            document.Text = file.Text;
            document.MarkSaved();
        }
        document.SessionId = session.Id;
        document.Revision = file.Revision;
        if (line is > 0) document.GoToLine(line.Value);
        document.IsEditable = isScript;
        document.Descriptor = new("file", session.Id, Argument: path);
        document.Reload = async updated =>
        {
            var project = await client.GetProjectDetailsAsync(updated.Id, token);
            if (!project.ScriptFiles.Contains(path) && !project.MetadataFiles.Contains(path))
            {
                if (!document.IsDirty) factory.CloseDockable(document);
                else
                {
                    document.IsEditable = false;
                    document.SaveCommand?.NotifyCanExecuteChanged();
                    Status = "This file was removed from the project. Copy your unsaved changes before closing it.";
                }
                return;
            }
            if (!document.IsDirty) await OpenProjectFileAsync(updated, path, activate: false);
        };
        document.SaveCommand = Command(async () =>
        {
            var current = await client.ReadProjectFileAsync(new(session.Id, path), token);
            if (current.Text != document.SavedText)
                throw new InvalidOperationException("This script changed in another editor. Copy your edits and reopen it before saving.");
            var text = document.Text;
            await client.WriteScriptAsync(new(session.Id, path, text, current.Revision), token);
            document.MarkSaved(text);
            await ApplyStateAsync(await client.GetStateAsync(token));
            Status = $"Saved script {Path.GetFileName(path)}.";
            AppendActivity(Status);
        }, () => document.IsEditable && document.IsDirty && !runningSessions.Contains(session.Id));
    }

    private SourceDocument? CreatePlaceholder(DocumentState item)
    {
        var descriptor = item.Descriptor;
        var session = Sessions.FirstOrDefault(session => session.Id == descriptor.SessionId);
        if (session is null) return null;
        var program = session.Programs.FirstOrDefault(program => program.Id == descriptor.ProgramId);
        SourceDocument? document = descriptor.Kind switch
        {
            "memory" when program is not null => new MemoryDocument { Id = item.Id, Title = item.Title, Text = "Loading...", Program = program, CanClose = true },
            "imports" when program is not null => new ImportsDocument { Id = item.Id, Title = item.Title, Text = "", CanClose = true },
            "file" when descriptor.Argument is { } path => new TextFileDocument { Id = item.Id, Title = item.Title, Text = "Loading...", Path = path, CanClose = true },
            "code" or "procedure" or "globals" when program is not null || descriptor.Kind == "procedure" =>
                new CodeDocument { Id = descriptor.Kind == "procedure" && Guid.TryParse(descriptor.Argument, out var legacy)
                        ? $"code-{session.Id:N}-{legacy:N}" : item.Id, Title = item.Title, Text = "", CanClose = true,
                    Program = program ?? session.Programs[0], SegmentAddress = descriptor.Kind == "globals" ? descriptor.Argument : null },
            "resource" when descriptor.Argument is { } saved
                && System.Text.Json.JsonSerializer.Deserialize<ResourceInfo>(saved, WireProtocol.Json) is { } resource =>
                new ResourceDocument { Id = item.Id, Title = item.Title, Text = "Loading...", Resource = resource, CanClose = true },
            "output" or "disassembly" or "symbols" =>
                new SourceDocument { Id = item.Id, Title = item.Title, Text = "Loading...", CanClose = true },
            _ => null
        };
        if (document is not null)
        {
            document.SessionId = session.Id;
            document.Descriptor = descriptor;
        }
        return document;
    }

    private async Task ReopenAsync(DocumentDescriptor descriptor)
    {
        var session = Sessions.First(item => item.Id == descriptor.SessionId);
        ProgramInfo Program() => session.Programs.FirstOrDefault(program => program.Id == descriptor.ProgramId)
            ?? throw new InvalidOperationException("The program is no longer in the project.");
        string Argument() => descriptor.Argument ?? throw new InvalidDataException("The saved document has no location.");
        switch (descriptor.Kind)
        {
        case "output": await LoadSourceAsync(session, Guid.Parse(Argument()), descriptor.Name ?? "output", procedure: false, activate: false); break;
        case "code" or "procedure": await OpenCodeAsync(session, Guid.Parse(Argument()), activate: false); break;
        case "disassembly": await LoadDisassemblyAsync(session, Program(), Argument(), activate: false); break;
        case "memory": await LoadMemoryAsync(session, Program(), Argument(), activate: false); break;
        case "imports": await LoadImportsDocumentAsync(session, Program(), activate: false); break;
        case "resource":
            await LoadResourceDocumentAsync(session, JsonSerializer.Deserialize<ResourceInfo>(Argument(), WireProtocol.Json)
                ?? throw new InvalidDataException("The saved resource is invalid."), activate: false);
            break;
        case "globals": await OpenGlobalsCodeAsync(session, Program(), Argument(), descriptor.Name ?? Argument(), activate: false); break;
        case "file": await OpenProjectFileAsync(session, Argument(), activate: false); break;
        case "symbols": await LoadSymbolsDocumentAsync(session, Program(), Argument(),
            descriptor.Name is null ? null : JsonSerializer.Deserialize<SymbolProvider>(descriptor.Name), activate: false); break;
        default: throw new InvalidDataException($"Unknown saved document kind: {descriptor.Kind}.");
        }
    }

    private async Task RestoreSavedLayoutAsync()
    {
        if (layoutRestored || preferences?.Data.Layout is not { } state) return;
        layoutRestored = true;
        var restored = new List<(SourceDocument Document, DocumentState State)>();
        var next = new WorkspaceLayout(this);
        global::Dock.Model.Controls.IRootDock root;
        try
        {
            root = next.RestoreLayout(state, item =>
            {
                var document = CreatePlaceholder(item);
                if (document is not null) restored.Add((document, item));
                return document;
            });
        }
        catch (InvalidDataException exception)
        {
            AppendActivity($"The saved window layout was not restored: {exception.Message}");
            return;
        }
        foreach (var window in Layout.Windows?.ToArray() ?? []) window.Exit();
        factory = next;
        Layout = root;
        factory.InitLayout(root);
        factory.CompleteRestore(root);
        foreach (var (document, item) in restored)
        {
            try { await ReopenAsync(item.Descriptor); }
            catch (Exception exception) when (exception is HostException or InvalidOperationException or InvalidDataException or FormatException)
            {
                factory.CloseDockable(document);
                AppendActivity($"Could not reopen {item.Title}: {exception.Message}");
            }
        }
        NotifyCommands();
    }
}
