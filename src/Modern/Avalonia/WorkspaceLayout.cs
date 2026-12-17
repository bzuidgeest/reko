using Dock.Avalonia.Controls;
using Dock.Model.Core;
using Dock.Model.Controls;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Protocol;
using System.Collections.ObjectModel;

namespace Reko.Modern.Avalonia;

public sealed class ProjectTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class ProceduresTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class DiagnosticsTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class OutputTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public class SourceDocument : Document
{
    private string text = "";
    private bool hasMore;
    private bool colorize;
    private IReadOnlyList<CodeLine>? lines;
    private IAsyncRelayCommand? loadMoreCommand;
    public required string Text { get => text; set { if (SetProperty(ref text, value)) { lines = null; OnPropertyChanged(nameof(Lines)); } } }
    // C sources are colored like the Forms code view; other documents are shown as plain lines.
    public bool Colorize { get => colorize; set { if (SetProperty(ref colorize, value)) { lines = null; OnPropertyChanged(nameof(Lines)); } } }
    public IReadOnlyList<CodeLine> Lines => lines ??= Colorize ? CSyntax.Colorize(Text) : CSyntax.Plain(Text);
    public int SelectedLine { get; set; } = -1;
    public int SelectionAnchor { get; set; } = -1;
    public IAsyncRelayCommand? CopyLinesCommand { get; set; }
    public bool HasMore { get => hasMore; set { SetProperty(ref hasMore, value); LoadMoreCommand?.NotifyCanExecuteChanged(); } }
    public IAsyncRelayCommand? LoadMoreCommand { get => loadMoreCommand; set => SetProperty(ref loadMoreCommand, value); }
    public Guid SessionId { get; set; }
    public long Revision { get; set; }
    public Func<SessionInfo, Task>? Reload { get; set; }
    public DocumentDescriptor? Descriptor { get; set; }
}

public sealed record DocumentDescriptor(string Kind, Guid SessionId, Guid? ProgramId = null, string? Argument = null, string? Name = null);

public sealed class TextFileDocument : SourceDocument
{
    private bool isEditable;
    private string savedText = "";
    internal string SavedText => savedText;
    private int caretIndex;
    public int CaretIndex { get => caretIndex; set => SetProperty(ref caretIndex, value); }

    public void GoToLine(int line)
    {
        int position = 0;
        while (line > 1 && position < Text.Length)
        {
            var c = Text[position++];
            if (c == '\r' && position < Text.Length && Text[position] == '\n') position++;
            if (c is '\r' or '\n') line--;
        }
        CaretIndex = position;
    }

    public required string Path { get; init; }
    public bool IsEditable { get => isEditable; set => SetProperty(ref isEditable, value); }
    public bool IsDirty => Text != savedText;
    private IAsyncRelayCommand? saveCommand;
    public IAsyncRelayCommand? SaveCommand { get => saveCommand; set => SetProperty(ref saveCommand, value); }
    public void MarkSaved(string? saved = null)
    {
        savedText = saved ?? Text;
        OnPropertyChanged(nameof(IsDirty));
        SaveCommand?.NotifyCanExecuteChanged();
    }
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(Text))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsDirty)));
            SaveCommand?.NotifyCanExecuteChanged();
        }
    }
}

public sealed class MemoryDocument : SourceDocument
{
    private string address = "";
    private string disassembly = "";
    private byte[] bytes = [];
    private string? nextAddress;
    private MemoryRegionInfo? selectedRegion;
    private readonly List<string> history = [];
    private int historyIndex = -1;
    public required ProgramInfo Program { get; init; }
    public string Address { get => address; set { SetProperty(ref address, value); GoCommand?.NotifyCanExecuteChanged(); } }
    public string Disassembly { get => disassembly; set => SetProperty(ref disassembly, value); }
    public byte[] Bytes { get => bytes; set => SetProperty(ref bytes, value); }
    public string? NextAddress { get => nextAddress; set { SetProperty(ref nextAddress, value); NextPageCommand?.NotifyCanExecuteChanged(); } }
    public ObservableCollection<MemoryRegionInfo> Regions { get; } = [];
    public MemoryRegionInfo? SelectedRegion
    {
        get => selectedRegion;
        set { SetProperty(ref selectedRegion, value); if (value is not null) Address = value.Address; }
    }
    public IAsyncRelayCommand? GoCommand { get; set; }
    public IAsyncRelayCommand? BackCommand { get; set; }
    public IAsyncRelayCommand? ForwardCommand { get; set; }
    public IAsyncRelayCommand? NextPageCommand { get; set; }
    public IAsyncRelayCommand? PreviousPageCommand { get; set; }
    public IAsyncRelayCommand<MemoryRegionInfo>? NavigateRegionCommand { get; set; }

    private IReadOnlyList<MemoryRow> rows = [];
    private IReadOnlyList<MemoryLabel> labels = [];
    private string? previousAddress;
    private int selectionStart, selectionEnd;
    private InstructionInfo? selectedInstruction;
    private ImageMapView? imageMap;
    private Visualization? visualization;
    private VisualizerInfo? selectedVisualizer;
    private string? selectedArchitecture;
    private bool pcRelative, canonical;
    public IReadOnlyList<MemoryRow> Rows { get => rows; set { SetProperty(ref rows, value); OnPropertyChanged(nameof(SelectionSummary)); } }
    public IReadOnlyList<MemoryLabel> Labels { get => labels; set => SetProperty(ref labels, value); }
    public string? PreviousAddress { get => previousAddress; set { SetProperty(ref previousAddress, value); PreviousPageCommand?.NotifyCanExecuteChanged(); } }
    public int SelectionStart { get => selectionStart; set { SetProperty(ref selectionStart, value); OnPropertyChanged(nameof(SelectionSummary)); } }
    public int SelectionEnd { get => selectionEnd; set { SetProperty(ref selectionEnd, value); OnPropertyChanged(nameof(SelectionSummary)); } }
    public int SelectionLength => Rows.Count == 0 ? 0 : Math.Abs(SelectionEnd - SelectionStart) + 1;
    public string? AddressAt(int index) => index >= 0 && index / 16 < Rows.Count && Rows[index / 16].Addresses is { } addresses
        && index % 16 < addresses.Count ? addresses[index % 16] : null;
    public string? SelectionStartAddress => AddressAt(Math.Min(SelectionStart, SelectionEnd));
    public string? SelectionEndAddress => AddressAt(Math.Max(SelectionStart, SelectionEnd));
    public string SelectionSummary => SelectionStartAddress is { } start
        ? SelectionLength == 1 ? $"Selected {start}" : $"Selected {start} - {SelectionEndAddress} ({SelectionLength} bytes)"
        : "No selection";
    public void SelectRange(int start, int end)
    {
        SelectionStart = start;
        SelectionEnd = end;
    }
    public ObservableCollection<InstructionInfo> Instructions { get; } = [];
    public InstructionInfo? SelectedInstruction { get => selectedInstruction; set { SetProperty(ref selectedInstruction, value); InstructionChanged?.Invoke(); } }
    public ImageMapView? ImageMap { get => imageMap; set => SetProperty(ref imageMap, value); }
    public long BytesPerCell { get; set; }
    public IReadOnlyList<VisualizerInfo> Visualizers { get; set; } = [];
    public VisualizerInfo? SelectedVisualizer { get => selectedVisualizer; set { if (SetProperty(ref selectedVisualizer, value)) OptionsChanged?.Invoke(); } }
    public Visualization? Visualization { get => visualization; set => SetProperty(ref visualization, value); }
    public IReadOnlyList<string> Architectures { get; set; } = [];
    public string? SelectedArchitecture { get => selectedArchitecture; set { if (SetProperty(ref selectedArchitecture, value)) OptionsChanged?.Invoke(); } }
    public bool PcRelative { get => pcRelative; set { if (SetProperty(ref pcRelative, value)) OptionsChanged?.Invoke(); } }
    public bool Canonical { get => canonical; set { if (SetProperty(ref canonical, value)) OptionsChanged?.Invoke(); } }
    public Action? OptionsChanged { get; set; }
    public Action? InstructionChanged { get; set; }
    public IAsyncRelayCommand? SelectCommand { get; set; }
    public IAsyncRelayCommand<MemoryTarget>? MapNavigateCommand { get; set; }
    public IRelayCommand? ZoomInCommand { get; set; }
    public IRelayCommand? ZoomOutCommand { get; set; }
    public IAsyncRelayCommand? CopyCommand { get; set; }
    public IAsyncRelayCommand? GoToPointerCommand { get; set; }
    public IAsyncRelayCommand? MarkTypeCommand { get; set; }
    public IAsyncRelayCommand? MarkProcedureCommand { get; set; }
    public IAsyncRelayCommand? EditProcedureCommand { get; set; }
    public IAsyncRelayCommand? FindReferencesCommand { get; set; }
    public IAsyncRelayCommand? FindPatternCommand { get; set; }
    public IAsyncRelayCommand? TextEncodingCommand { get; set; }
    public IAsyncRelayCommand? CopyInstructionCommand { get; set; }
    public IAsyncRelayCommand? EditAnnotationCommand { get; set; }
    public IAsyncRelayCommand? JumpTableCommand { get; set; }
    public IAsyncRelayCommand? InstructionRegistersCommand { get; set; }
    public IAsyncRelayCommand? CallSiteCommand { get; set; }
    public IAsyncRelayCommand<InstructionPart>? FollowCommand { get; set; }
    public IAsyncRelayCommand? OpenTargetInNewWindowCommand { get; set; }
    public IEnumerable<IAsyncRelayCommand?> SelectionCommands => [CopyCommand, GoToPointerCommand, MarkTypeCommand, MarkProcedureCommand,
        EditProcedureCommand, FindReferencesCommand, FindPatternCommand, CopyInstructionCommand, EditAnnotationCommand, JumpTableCommand, InstructionRegistersCommand,
        CallSiteCommand, OpenTargetInNewWindowCommand, PreviousPageCommand, TextEncodingCommand];
    public bool CanGoBack => historyIndex > 0;
    public bool CanGoForward => historyIndex + 1 < history.Count;
    public string HistoryAddress(int delta) => history[historyIndex + delta];
    public void CommitLocation(string current, int historyDelta = 0)
    {
        if (historyDelta != 0)
            historyIndex += historyDelta;
        else if (historyIndex < 0 || history[historyIndex] != current)
        {
            history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
            history.Add(current);
            if (history.Count > 256) history.RemoveAt(0);
            historyIndex = history.Count - 1;
        }
        Address = current;
        BackCommand?.NotifyCanExecuteChanged();
        ForwardCommand?.NotifyCanExecuteChanged();
    }
}

// The Windows Forms combined code view: the whole-program mixed code/data listing beside the code of every procedure
// (or a segment's globals) or a control flow graph. Both panes are host-side virtual documents scrolled in step.
public sealed class CodeDocument : SourceDocument
{
    private string address = "";
    private IReadOnlyList<CodeLine> listing = [];
    private IReadOnlyList<CodeLine> code = [];
    private int selectedListing = -1, listingAnchor = -1, selectedCode = -1, codeAnchor = -1, listingTop, codeTop;
    private string? mirroredAddress;
    private bool showGraph;
    private FlowGraph? graph;
    private FlowGraphNode? selectedNode;
    private double zoom = 1;
    private Guid? procedureId;
    private string? procedureName;
    private AnalysisStage stage;
    private string activePane = "listing";
    private readonly List<string> history = [];
    private int historyIndex = -1;
    public required ProgramInfo Program { get; init; }
    // Set for a segment's globals view (Forms DisplayGlobals); null for procedure views.
    public string? SegmentAddress { get; init; }
    public bool IsGlobals => SegmentAddress is not null;
    // The procedure the view was opened for; Forms uses it for the window title and the control graph.
    public ProcedureInfo? OpenedProcedure { get; set; }
    // The procedure shown at the top of the code pane.
    public Guid? ProcedureId { get => procedureId; set { SetProperty(ref procedureId, value); NotifyCommands(); } }
    public string? ProcedureName { get => procedureName; set { SetProperty(ref procedureName, value); OnPropertyChanged(nameof(CodeHeader)); } }
    public AnalysisStage Stage { get => stage; set { SetProperty(ref stage, value); OnPropertyChanged(nameof(CodeHeader)); } }
    public string CodeHeader => IsGlobals ? "Global variables"
        : $"{(Stage == AnalysisStage.Completed ? "Decompiled code" : "Intermediate code")}{(ProcedureName is { } name ? "  |  " + name : "")}";
    public string Address { get => address; set { SetProperty(ref address, value); GoCommand?.NotifyCanExecuteChanged(); } }
    public IReadOnlyList<CodeLine> Listing { get => listing; set => SetProperty(ref listing, value); }
    public IReadOnlyList<CodeLine> Code { get => code; set => SetProperty(ref code, value); }
    public int ListingTop { get => listingTop; set { if (SetProperty(ref listingTop, value)) ListingScrolled?.Invoke(); } }
    public int CodeTop { get => codeTop; set { if (SetProperty(ref codeTop, value)) CodeScrolled?.Invoke(); } }
    // Positions the panes without raising the scroll handlers, when the host mapped one pane to the other.
    public void SetListingTop(int line) { listingTop = line; OnPropertyChanged(nameof(ListingTop)); }
    public void SetCodeTop(int line) { codeTop = line; OnPropertyChanged(nameof(CodeTop)); }
    public int SelectedListing
    {
        get => selectedListing;
        set
        {
            if (!SetProperty(ref selectedListing, value)) return;
            activePane = "listing";
            MirroredAddress = SelectedListingLine?.Address;
            NotifyCommands();
        }
    }
    public int ListingAnchor { get => listingAnchor; set => SetProperty(ref listingAnchor, value); }
    public int SelectedCode
    {
        get => selectedCode;
        set
        {
            if (!SetProperty(ref selectedCode, value)) return;
            activePane = "code";
            MirroredAddress = SelectedCodeLine?.Address ?? MirroredAddress;
            NotifyCommands();
        }
    }
    public int CodeAnchor { get => codeAnchor; set => SetProperty(ref codeAnchor, value); }
    public CodeLine? SelectedListingLine => selectedListing >= 0 && selectedListing < listing.Count ? listing[selectedListing] : null;
    public CodeLine? SelectedCodeLine => selectedCode >= 0 && selectedCode < code.Count ? code[selectedCode] : null;
    public string? MirroredAddress { get => mirroredAddress; set => SetProperty(ref mirroredAddress, value); }
    // "listing" or "code": the pane the last selection or focus was in, as Forms uses the focused text view.
    public string ActivePane { get => activePane; set { activePane = value; NotifyCommands(); } }
    public bool ShowGraph { get => showGraph; set { SetProperty(ref showGraph, value); OnPropertyChanged(nameof(ShowCode)); NotifyCommands(); } }
    public bool ShowCode => !showGraph;
    public FlowGraph? Graph { get => graph; set => SetProperty(ref graph, value); }
    public FlowGraphNode? SelectedNode { get => selectedNode; set { SetProperty(ref selectedNode, value); NotifyCommands(); } }
    public double Zoom { get => zoom; set => SetProperty(ref zoom, value); }
    public int SyncGeneration { get; set; }
    public Action? ListingScrolled { get; set; }
    public Action? CodeScrolled { get; set; }
    public IAsyncRelayCommand? GoCommand { get; set; }
    public IAsyncRelayCommand? BackCommand { get; set; }
    public IAsyncRelayCommand? ForwardCommand { get; set; }
    public IAsyncRelayCommand<CodeSpan>? NavigateCommand { get; set; }
    public IAsyncRelayCommand<FlowGraphNode>? NodeCommand { get; set; }
    public IAsyncRelayCommand? ViewCodeCommand { get; set; }
    public IAsyncRelayCommand? ViewGraphCommand { get; set; }
    public IAsyncRelayCommand? OpenInNewTabCommand { get; set; }
    public IAsyncRelayCommand? EditDeclarationCommand { get; set; }
    public IAsyncRelayCommand? EditCommentCommand { get; set; }
    public IAsyncRelayCommand? EditLabelCommand { get; set; }
    public IAsyncRelayCommand? CopyCommand { get; set; }
    public IAsyncRelayCommand? TextEncodingCommand { get; set; }
    public IRelayCommand? ActivateListingCommand { get; set; }
    public IRelayCommand? ActivateCodeCommand { get; set; }
    public IRelayCommand? ZoomInCommand { get; set; }
    public IRelayCommand? ZoomOutCommand { get; set; }
    public IRelayCommand? ZoomResetCommand { get; set; }
    public IEnumerable<IRelayCommand?> Commands => [GoCommand, BackCommand, ForwardCommand, ViewCodeCommand, ViewGraphCommand,
        OpenInNewTabCommand, EditDeclarationCommand, EditCommentCommand, EditLabelCommand, CopyCommand, TextEncodingCommand];
    public void NotifyCommands()
    {
        foreach (var command in Commands) command?.NotifyCanExecuteChanged();
    }
    public bool CanGoBack => historyIndex > 0;
    public bool CanGoForward => historyIndex + 1 < history.Count;
    public string HistoryAddress(int delta) => history[historyIndex + delta];
    public void CommitLocation(string current, int historyDelta = 0)
    {
        if (historyDelta != 0)
            historyIndex += historyDelta;
        else if (historyIndex < 0 || history[historyIndex] != current)
        {
            history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
            history.Add(current);
            if (history.Count > 256) history.RemoveAt(0);
            historyIndex = history.Count - 1;
        }
        Address = current;
        BackCommand?.NotifyCanExecuteChanged();
        ForwardCommand?.NotifyCanExecuteChanged();
    }
}

// The Forms resource editor: a decoded preview where the engine recognizes the format, and the bytes as a hex dump.
public sealed class ResourceDocument : SourceDocument
{
    private ResourcePreviewInfo? preview;
    private global::Avalonia.Media.Imaging.Bitmap? image;
    private int selectedTab;
    public required ResourceInfo Resource { get; set; }
    public ResourcePreviewInfo? Preview
    {
        get => preview;
        set
        {
            SetProperty(ref preview, value);
            foreach (var name in new[] { nameof(Kind), nameof(Description), nameof(IsImage), nameof(IsText), nameof(IsTable), nameof(IsBinary),
                nameof(PreviewText), nameof(Entries) })
                OnPropertyChanged(name);
        }
    }
    public string Kind => Preview?.Kind ?? "Binary";
    public string Description => Preview is { } info ? $"{info.Description}  |  {Resource.Type}  |  {Resource.Length:N0} bytes" : "Loading...";
    public bool IsImage => Kind == "Image" && Image is not null;
    public bool IsText => Kind == "Text";
    public bool IsTable => Kind is "Table" or "Audio";
    public bool IsBinary => !IsImage && !IsText && !IsTable;
    public string? PreviewText => Preview?.Text;
    public IReadOnlyList<ResourceEntry> Entries => Preview?.Entries ?? [];
    public global::Avalonia.Media.Imaging.Bitmap? Image { get => image; set { SetProperty(ref image, value); OnPropertyChanged(nameof(IsImage)); OnPropertyChanged(nameof(IsBinary)); } }
    public int SelectedTab { get => selectedTab; set => SetProperty(ref selectedTab, value); }
    public IAsyncRelayCommand? SaveCommand { get; set; }
}

public sealed class ImportsDocument : SourceDocument
{
    private ImportInfo? selectedImport;
    private ImportSort sortBy = ImportSort.Address;
    private bool descending;
    public ImportSort SortBy { get => sortBy; set { SetProperty(ref sortBy, value); OnPropertyChanged(nameof(SortIndicator)); } }
    public bool Descending { get => descending; set { SetProperty(ref descending, value); OnPropertyChanged(nameof(SortIndicator)); } }
    public string SortIndicator => $"Sorted by {SortBy.ToString().ToLowerInvariant()} {(Descending ? "(descending)" : "(ascending)")}";
    public IAsyncRelayCommand<string>? SortCommand { get; set; }
    public ObservableCollection<ImportInfo> Imports { get; } = [];
    public ImportInfo? SelectedImport { get => selectedImport; set { SetProperty(ref selectedImport, value); NavigateCommand?.NotifyCanExecuteChanged(); } }
    public IAsyncRelayCommand? NavigateCommand { get; set; }
}

public sealed class ProjectNode : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool isExpanded;
    public required string Title { get; set => SetProperty(ref field, value); }
    public required string Kind { get; init; }
    public string? ToolTip { get; init; }
    public Guid SessionId { get; init; }
    public Guid? ProgramId { get; init; }
    public object? Item { get; init; }
    public ObservableCollection<ProjectNode> Children { get; } = [];
    // Loads children the first time the node is expanded, as the Forms browser populates segment nodes.
    public Func<ProjectNode, Task>? LoadChildren { get; set; }
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (!SetProperty(ref isExpanded, value) || !value || LoadChildren is not { } load) return;
            LoadChildren = null;
            _ = load(this);
        }
    }
}

public sealed class MemoryTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class SearchTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class CallGraphTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}
public sealed class ResourcesTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}

public sealed class WorkspaceLayout(MainViewModel workspace) : Factory
{
    private readonly Dictionary<string, SourceDocument> sources = [];
    public DocumentDock Documents { get; private set; } = new();
    public Dictionary<string, Tool> Tools { get; } = [];
    public SourceDocument[] OpenDocuments
    {
        get
        {
            foreach (var id in sources.Where(item => item.Value.Owner is not IDock owner
                || owner.VisibleDockables?.Contains(item.Value) != true).Select(item => item.Key).ToArray())
                sources.Remove(id);
            return sources.Values.ToArray();
        }
    }

    private SourceDocument CreateTools()
    {
        Tools.Clear();
        var project = new ProjectTool(workspace) { Id = "Project", Title = "Project", CanClose = false };
        var procedures = new ProceduresTool(workspace) { Id = "Procedures", Title = "Procedures", CanClose = false };
        var diagnostics = new DiagnosticsTool(workspace) { Id = "Diagnostics", Title = "Diagnostics", CanClose = false };
        var output = new OutputTool(workspace) { Id = "Output", Title = "Console", CanClose = false };
        var memory = new MemoryTool(workspace) { Id = "Memory", Title = "Memory", CanClose = false };
        var search = new SearchTool(workspace) { Id = "Search", Title = "Find results", CanClose = false };
        var callGraph = new CallGraphTool(workspace) { Id = "CallGraph", Title = "Call graph", CanClose = false };
        var resources = new ResourcesTool(workspace) { Id = "Resources", Title = "Resources", CanClose = false };
        foreach (var tool in new Tool[] { project, procedures, diagnostics, output, memory, search, callGraph, resources })
            Tools[tool.Id] = tool;
        return new SourceDocument
        {
            Id = "Welcome",
            Title = "Start",
            CanClose = false,
            Text = "Reko Decompiler\n\nCtrl+O   Open a binary or Reko project\nF5       Decompile the selected project\nCtrl+M   Open the integrated memory workspace\nCtrl+F   Find bytes or text\n\nProject: expand programs to browse segments, resources, imports and output.\nProcedures: select a procedure to open source or inspect its address.\nMemory View: image map, selectable hex/text, linked disassembly and visualizers.\n\nAnalysis runs in the Reko host. Navigation and window layout stay in this UI."
        };
    }

    public override IRootDock CreateLayout()
    {
        var welcome = CreateTools();
        var (project, procedures, memory, resources) = (Tools["Project"], Tools["Procedures"], Tools["Memory"], Tools["Resources"]);
        var (diagnostics, search, callGraph, output) = (Tools["Diagnostics"], Tools["Search"], Tools["CallGraph"], Tools["Output"]);
        sources.Clear();
        sources[welcome.Id] = welcome;
        Documents = new DocumentDock
        {
            Id = "Documents",
            IsCollapsable = false,
            Proportion = 0.75,
            CanCreateDocument = false,
            ActiveDockable = welcome,
            VisibleDockables = CreateList<IDockable>(welcome)
        };
        var bottom = new ToolDock
        {
            Id = "Bottom",
            Proportion = 0.25,
            Alignment = Alignment.Bottom,
            ActiveDockable = diagnostics,
            VisibleDockables = CreateList<IDockable>(diagnostics, search, callGraph, output)
        };
        var center = new ProportionalDock
        {
            Id = "Center",
            Orientation = Orientation.Vertical,
            Proportion = 0.8,
            VisibleDockables = CreateList<IDockable>(Documents, new ProportionalDockSplitter(), bottom)
        };
        var explorer = new ToolDock
        {
            Id = "Explorer",
            Proportion = 0.25,
            Alignment = Alignment.Left,
            ActiveDockable = project,
            VisibleDockables = CreateList<IDockable>(project, procedures, memory, resources)
        };
        var content = new ProportionalDock
        {
            Id = "Content",
            Orientation = Orientation.Horizontal,
            VisibleDockables = CreateList<IDockable>(explorer, new ProportionalDockSplitter(), center)
        };
        return CreateRoot(content);
    }

    private IRootDock CreateRoot(IDockable content)
    {
        var root = CreateRootDock();
        root.Id = "Root";
        root.IsCollapsable = false;
        root.ActiveDockable = content;
        root.DefaultDockable = content;
        root.VisibleDockables = CreateList<IDockable>(content);
        return root;
    }

    public override void InitLayout(IDockable layout)
    {
        HostWindowLocator = new Dictionary<string, Func<IHostWindow?>>
        {
            [nameof(IDockWindow)] = () => new HostWindow()
        };
        base.InitLayout(layout);
    }

    public SourceDocument AddSource(string id, string name, string text, bool activate = true)
    {
        var existing = OpenDocuments.FirstOrDefault(document => document.Id == id);
        if (existing is not null)
        {
            existing.Text = text;
            existing.Title = name;
            if (activate) SetActiveDockable(existing);
            return existing;
        }
        var document = new SourceDocument { Id = id, Title = name, Text = text, CanClose = true };
        AddDockable(Documents, document);
        sources[id] = document;
        if (activate) SetActiveDockable(document);
        return document;
    }

    public T AddDocument<T>(T document, bool activate = true) where T : SourceDocument
    {
        var existing = OpenDocuments.OfType<T>().FirstOrDefault(item => item.Id == document.Id);
        if (existing is not null)
        {
            if (activate) SetActiveDockable(existing);
            return existing;
        }
        AddDockable(Documents, document);
        sources[document.Id] = document;
        if (activate) SetActiveDockable(document);
        return document;
    }

    public void ShowTool(string id)
    {
        if (Tools.TryGetValue(id, out var tool))
        {
            SetActiveDockable(tool);
            if (tool.Owner is IDock owner) SetFocusedDockable(owner, tool);
        }
        else
            throw new InvalidOperationException($"Unknown workspace tool: {id}.");
    }

    private IEnumerable<IRootDock> Roots(IRootDock root) =>
        new[] { root }.Concat((root.Windows ?? []).Select(window => window.Layout).OfType<IRootDock>());

    private static IEnumerable<IDockable> Descendants(IDockable dockable) =>
        new[] { dockable }.Concat(dockable is IDock dock ? (dock.VisibleDockables ?? []).SelectMany(Descendants) : []);

    public IDocumentDock[] DocumentDocks(IRootDock root) =>
        Roots(root).SelectMany(Descendants).OfType<IDocumentDock>().ToArray();

    // Implements the Forms Windows menu (Cascade, Tile) with Dock's MDI document layout.
    public void ArrangeDocuments(IRootDock root, string arrangement)
    {
        foreach (var dock in DocumentDocks(root))
        {
            if (arrangement == "Tabbed")
            {
                SetDocumentDockLayoutModeTabbed(dock);
                continue;
            }
            SetDocumentDockLayoutModeMdi(dock);
            switch (arrangement)
            {
            case "Cascade": MdiLayoutHelper.CascadeDocuments(dock); break;
            case "TileHorizontal": MdiLayoutHelper.TileDocumentsHorizontal(dock); break;
            case "TileVertical": MdiLayoutHelper.TileDocumentsVertical(dock); break;
            default: throw new InvalidOperationException($"Unknown document arrangement: {arrangement}.");
            }
        }
    }

    public LayoutState CaptureLayout(IRootDock root)
    {
        var content = root.VisibleDockables?.FirstOrDefault()
            ?? throw new InvalidOperationException("The workspace layout has no content.");
        var pinned = new List<PinnedToolState>();
        void Pinned(string side, IList<IDockable>? items)
        {
            foreach (var item in items ?? [])
                if (Tools.ContainsKey(item.Id))
                    pinned.Add(new(side, item.Id, (item.OriginalOwner ?? item.Owner)?.Id));
        }
        Pinned("Left", root.LeftPinnedDockables);
        Pinned("Right", root.RightPinnedDockables);
        Pinned("Top", root.TopPinnedDockables);
        Pinned("Bottom", root.BottomPinnedDockables);
        var windows = (root.Windows ?? []).Where(window => window.Layout?.VisibleDockables?.FirstOrDefault() is not null)
            .Select(window => new FloatingWindowState(window.X, window.Y, window.Width, window.Height,
                Capture(window.Layout!.VisibleDockables![0]))).ToArray();
        return new LayoutState(LayoutState.CurrentVersion, Capture(content), windows, pinned);
    }

    private static DockNodeState Capture(IDockable dockable) => dockable switch
    {
        IProportionalDockSplitter => new("splitter"),
        IToolDock tools => new("tools", tools.Id, Proportion: tools.Proportion, Alignment: tools.Alignment.ToString(),
            Active: tools.ActiveDockable?.Id, Tools: (tools.VisibleDockables ?? []).OfType<Tool>().Select(tool => tool.Id).ToArray()),
        IDocumentDock documents => new("documents", documents.Id, Proportion: documents.Proportion,
            LayoutMode: documents.LayoutMode.ToString(), Active: documents.ActiveDockable?.Id,
            Documents: (documents.VisibleDockables ?? []).OfType<SourceDocument>().Select(DocumentStateOf).OfType<DocumentState>().ToArray()),
        IProportionalDock proportional => new("proportional", proportional.Id, Orientation: proportional.Orientation.ToString(),
            Proportion: proportional.Proportion, Children: (proportional.VisibleDockables ?? []).Select(Capture).ToArray()),
        _ => throw new InvalidOperationException($"Unsupported dock element: {dockable.GetType().Name}.")
    };

    private static DocumentState? DocumentStateOf(SourceDocument document)
    {
        var descriptor = document.Id == "Welcome" ? new DocumentDescriptor("welcome", Guid.Empty) : document.Descriptor;
        if (descriptor is null)
            return null;
        var bounds = document.MdiBounds;
        return new DocumentState(document.Id, document.Title, descriptor, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            document.MdiState.ToString());
    }

    // Recreates the saved arrangement; documents are placeholders that the workspace reloads from the host.
    public IRootDock RestoreLayout(LayoutState state, Func<DocumentState, SourceDocument?> createDocument)
    {
        if (state.Version != LayoutState.CurrentVersion)
            throw new InvalidDataException("The saved workspace layout uses an unsupported version.");
        var welcome = CreateTools();
        sources.Clear();
        var used = new HashSet<string>();
        var pinned = state.Pinned.Select(item => item.Tool).ToHashSet();
        T Parse<T>(string? value) where T : struct, Enum =>
            Enum.TryParse<T>(value, out var result) ? result : throw new InvalidDataException($"Invalid layout value: {value}.");
        double Proportion(double value) => double.IsNaN(value) || (value > 0 && value <= 1) ? value
            : throw new InvalidDataException("Invalid pane proportion in the saved layout.");
        IDockable Build(DockNodeState node)
        {
            switch (node.Type)
            {
            case "splitter": return new ProportionalDockSplitter();
            case "proportional":
                return new ProportionalDock
                {
                    Id = node.Id ?? "", Orientation = Parse<Orientation>(node.Orientation), Proportion = Proportion(node.Proportion),
                    VisibleDockables = CreateList((node.Children ?? []).Select(Build).ToArray())
                };
            case "tools":
                var tools = (node.Tools ?? []).Concat(state.Pinned.Where(item => item.Owner == node.Id).Select(item => item.Tool))
                    .Select(id => Tools.TryGetValue(id, out var tool) && used.Add(id) ? tool
                        : throw new InvalidDataException($"Invalid or duplicate tool in the saved layout: {id}.")).ToArray();
                return new ToolDock
                {
                    Id = node.Id ?? "", Proportion = Proportion(node.Proportion), Alignment = Parse<Alignment>(node.Alignment),
                    VisibleDockables = CreateList<IDockable>(tools),
                    ActiveDockable = tools.FirstOrDefault(tool => tool.Id == node.Active && !pinned.Contains(tool.Id))
                        ?? tools.FirstOrDefault(tool => !pinned.Contains(tool.Id))
                };
            case "documents":
                var documents = new List<IDockable>();
                foreach (var item in node.Documents ?? [])
                {
                    var document = item.Descriptor.Kind == "welcome" ? welcome : createDocument(item);
                    if (document is null || !used.Add("document:" + document.Id)) continue;
                    document.MdiBounds = new DockRect(item.X, item.Y, item.Width, item.Height);
                    document.MdiState = Parse<MdiWindowState>(item.MdiState);
                    sources[document.Id] = document;
                    documents.Add(document);
                }
                var dock = new DocumentDock
                {
                    Id = node.Id ?? "", Proportion = Proportion(node.Proportion), CanCreateDocument = false,
                    IsCollapsable = node.Id != "Documents", LayoutMode = Parse<DocumentLayoutMode>(node.LayoutMode),
                    VisibleDockables = CreateList(documents.ToArray())
                };
                dock.ActiveDockable = documents.FirstOrDefault(document => document.Id == node.Active) ?? documents.FirstOrDefault();
                return dock;
            default: throw new InvalidDataException($"Unknown element in the saved layout: {node.Type}.");
            }
        }
        var content = Build(state.Content);
        var windows = state.Windows.Select(window => (window, Build(window.Content))).ToArray();
        var missing = Tools.Keys.Where(id => !used.Contains(id)).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"The saved layout omits workspace tools: {string.Join(", ", missing)}.");
        Documents = Descendants(content).OfType<DocumentDock>().FirstOrDefault(dock => dock.Id == "Documents")
            ?? throw new InvalidDataException("The saved layout has no main document area.");
        var root = CreateRoot(content);
        foreach (var (saved, windowContent) in windows)
        {
            var window = CreateWindowFrom(windowContent)
                ?? throw new InvalidDataException("A floating window in the saved layout could not be recreated.");
            AddWindow(root, window);
            window.X = saved.X;
            window.Y = saved.Y;
            window.Width = saved.Width;
            window.Height = saved.Height;
        }
        restoredPins = state.Pinned;
        return root;
    }

    private IReadOnlyList<PinnedToolState> restoredPins = [];

    public void CompleteRestore(IRootDock root)
    {
        foreach (var pin in restoredPins)
            PinDockable(Tools[pin.Tool]);
        restoredPins = [];
        foreach (var window in root.Windows ?? [])
            window.Present(false);
    }

    public void RestoreDocument(SourceDocument document)
    {
        AddDockable(Documents, document);
        sources[document.Id] = document;
        SetActiveDockable(document);
    }
}
