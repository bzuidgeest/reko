using Dock.Avalonia.Controls;
using Dock.Model.Core;
using Dock.Model.Controls;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;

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
    public required string Text { get; init; }
}

public sealed class WorkspaceLayout(MainViewModel workspace) : Factory
{
    public DocumentDock Documents { get; private set; } = new();

    public override IRootDock CreateLayout()
    {
        var project = new ProjectTool(workspace) { Id = "Project", Title = "Project", CanClose = false };
        var procedures = new ProceduresTool(workspace) { Id = "Procedures", Title = "Procedures", CanClose = false };
        var diagnostics = new DiagnosticsTool(workspace) { Id = "Diagnostics", Title = "Diagnostics", CanClose = false };
        var output = new OutputTool(workspace) { Id = "Output", Title = "Output", CanClose = false };
        var welcome = new SourceDocument
        {
            Id = "Welcome",
            Title = "Start",
            CanClose = false,
            Text = "REKO\n\nOpen a binary, then choose Decompile (F5).\n\nProject and analysis state belong to the host.\nOther Avalonia or MCP clients can attach to the same host.\n\nThis is the first slice of a new Windows-Forms-inspired frontend,\nnot a feature-complete port."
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
            VisibleDockables = CreateList<IDockable>(project, procedures)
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

    public void AddSource(string id, string name, string text)
    {
        var existing = Documents.VisibleDockables?.FirstOrDefault(document => document.Id == id);
        if (existing is not null)
        {
            SetActiveDockable(existing);
            return;
        }
        var document = new SourceDocument { Id = id, Title = name, Text = text, CanClose = true };
        AddDockable(Documents, document);
        SetActiveDockable(document);
    }
}
