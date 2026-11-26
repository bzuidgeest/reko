using Dock.Avalonia.Controls;
using Dock.Model.Core;
using Dock.Model.Controls;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using CommunityToolkit.Mvvm.Input;
using Reko.Modern.Protocol;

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
public sealed class SourceDocument : Document
{
    private string text = "";
    private bool hasMore;
    private IAsyncRelayCommand? loadMoreCommand;
    public required string Text { get => text; set => SetProperty(ref text, value); }
    public bool HasMore { get => hasMore; set { SetProperty(ref hasMore, value); LoadMoreCommand?.NotifyCanExecuteChanged(); } }
    public IAsyncRelayCommand? LoadMoreCommand { get => loadMoreCommand; set => SetProperty(ref loadMoreCommand, value); }
    public Guid SessionId { get; set; }
    public long Revision { get; set; }
    public Func<SessionInfo, Task>? Reload { get; set; }
}

public sealed class MemoryTool(MainViewModel workspace) : Tool
{
    public MainViewModel Workspace { get; } = workspace;
}

public sealed class WorkspaceLayout(MainViewModel workspace) : Factory
{
    private readonly Dictionary<string, SourceDocument> sources = [];
    public DocumentDock Documents { get; private set; } = new();
    public SourceDocument[] OpenDocuments
    {
        get
        {
            foreach (var id in sources.Where(item => item.Value.Owner is null).Select(item => item.Key).ToArray())
                sources.Remove(id);
            return sources.Values.ToArray();
        }
    }

    public override IRootDock CreateLayout()
    {
        var project = new ProjectTool(workspace) { Id = "Project", Title = "Project", CanClose = false };
        var procedures = new ProceduresTool(workspace) { Id = "Procedures", Title = "Procedures", CanClose = false };
        var diagnostics = new DiagnosticsTool(workspace) { Id = "Diagnostics", Title = "Diagnostics", CanClose = false };
        var output = new OutputTool(workspace) { Id = "Output", Title = "Output", CanClose = false };
        var memory = new MemoryTool(workspace) { Id = "Memory", Title = "Memory", CanClose = false };
        var welcome = new SourceDocument
        {
            Id = "Welcome",
            Title = "Start",
            CanClose = false,
            Text = "REKO\n\nOpen a binary or project, then choose Decompile (F5).\nUse File > Open raw image for explicit architecture settings.\n\nProject state, revisions and edits belong to the host.\nAvalonia and MCP clients share the same persistent sessions.\n\nSelect a procedure to open source or navigate to memory/disassembly.\nUse Load next page for bounded document reads.\n\nThis is a new Windows-Forms-inspired frontend,\nnot yet a feature-complete port."
        };
        Documents = new DocumentDock
        {
            Id = "Documents",
            IsCollapsable = false,
            Proportion = 0.75,
            ActiveDockable = welcome,
            VisibleDockables = CreateList<IDockable>(welcome)
        };
        var bottom = new ToolDock
        {
            Proportion = 0.25,
            Alignment = Alignment.Bottom,
            ActiveDockable = diagnostics,
            VisibleDockables = CreateList<IDockable>(diagnostics, output)
        };
        var center = new ProportionalDock
        {
            Orientation = Orientation.Vertical,
            Proportion = 0.8,
            VisibleDockables = CreateList<IDockable>(Documents, new ProportionalDockSplitter(), bottom)
        };
        var explorer = new ToolDock
        {
            Proportion = 0.2,
            Alignment = Alignment.Left,
            ActiveDockable = project,
            VisibleDockables = CreateList<IDockable>(project, procedures, memory)
        };
        var content = new ProportionalDock
        {
            Orientation = Orientation.Horizontal,
            VisibleDockables = CreateList<IDockable>(explorer, new ProportionalDockSplitter(), center)
        };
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

    public void RestoreDocument(SourceDocument document)
    {
        AddDockable(Documents, document);
        sources[document.Id] = document;
        SetActiveDockable(document);
    }
}
