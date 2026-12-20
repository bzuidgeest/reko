using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace Reko.Modern.Avalonia;

public partial class StartWindow : Window
{
    private MainViewModel? workspace;
    private Action? enter;
    private bool opening;

    public StartWindow()
    {
        InitializeComponent();
        Search.TextChanged += (_, _) => RefreshLists();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Alt)
            {
                Search.Focus();
                Search.SelectAll();
                e.Handled = true;
            }
        };
        Closed += (_, _) =>
        {
            if (workspace is null) return;
            workspace.AvailableProjects.CollectionChanged -= ProjectsChanged;
            workspace.PropertyChanged -= StateChanged;
            workspace.ProjectActivated -= EnterProject;
            enter = null;
        };
    }

    internal void Attach(MainViewModel model, Action showWorkspace)
    {
        workspace = model;
        enter = showWorkspace;
        model.AvailableProjects.CollectionChanged += ProjectsChanged;
        model.PropertyChanged += StateChanged;
        model.ProjectActivated += EnterProject;
        RefreshLists();
        UpdateState();
    }

    // Let the workspace paint while project details and saved tabs load.
    private void EnterProject()
    {
        if (opening) enter?.Invoke();
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsBusy) or nameof(MainViewModel.IsConnected) or nameof(MainViewModel.Status))
            UpdateState();
    }

    private void UpdateState()
    {
        if (workspace is null) return;
        Choices.IsEnabled = ContinueButton.IsEnabled = workspace.IsConnected && !workspace.IsBusy && !opening;
        Message.Text = opening ? "Opening…" : workspace.Status;
    }

    private void ProjectsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshLists();

    private void RefreshLists()
    {
        if (workspace is null) return;
        var query = Search.Text?.Trim() ?? "";
        bool Matches(string path) => path.Contains(query, StringComparison.OrdinalIgnoreCase);
        Shared.Children.Clear();
        Recent.Children.Clear();
        foreach (var project in workspace.AvailableProjects)
        {
            if (workspace.IsHiddenOnStart(project.Id)) continue;
            var path = project.ProjectPath ?? project.InputPath;
            if (Matches(path) || Matches(project.InputPath))
                AddEntry(Shared, new RecentInput(path), project.Id, $"{project.AnalysisStage}  ·  Revision {project.Revision}",
                    () => workspace.JoinProjectAsync(project.Id));
        }
        foreach (var file in workspace.RecentInputs)
        {
            if (Matches(file.Path))
                AddEntry(Recent, file, null, null, () => workspace.OpenRecentCommand.ExecuteAsync(file));
        }
        if (query.Length > 0) Shared.IsVisible = Recent.IsVisible = true;
        SetHeading(SharedHeader, Shared, "Open projects");
        SetHeading(RecentHeader, Recent, "Recent projects");
        if (Shared.Children.Count == 0) AddHint(Shared, query.Length > 0 ? "No matching projects" : "No projects open");
        if (Recent.Children.Count == 0) AddHint(Recent, query.Length > 0 ? "No matching projects" : "No recent projects yet");
    }

    private static void AddHint(StackPanel list, string text) =>
        list.Children.Add(new TextBlock { Text = text, Margin = new Thickness(10, 4), Opacity = 0.75 });

    private static void SetHeading(Button header, StackPanel list, string title) =>
        header.Content = (list.IsVisible ? "⌄   " : "›   ") + title;

    private void ToggleShared(object? sender, RoutedEventArgs e)
    {
        Shared.IsVisible = !Shared.IsVisible;
        SetHeading(SharedHeader, Shared, "Open projects");
    }

    private void ToggleRecent(object? sender, RoutedEventArgs e)
    {
        Recent.IsVisible = !Recent.IsVisible;
        SetHeading(RecentHeader, Recent, "Recent projects");
    }

    private void AddEntry(StackPanel list, RecentInput input, Guid? sessionId, string? detail, Func<Task> open)
    {
        var path = input.Path;
        var title = new DockPanel();
        if (detail is not null)
        {
            var badge = new TextBlock { Text = detail, FontSize = 12, Opacity = 0.8, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(badge, global::Avalonia.Controls.Dock.Right);
            title.Children.Add(badge);
        }
        title.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button
        {
            Classes = { "link" }, HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 3,
                Children = { title, new TextBlock { Text = path, FontSize = 13, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis } }
            }
        };
        AutomationPropertiesHelper.SetName(button, path);
        ToolTip.SetTip(button, path);
        var remove = new MenuItem { Header = "Remove from list" };
        remove.Click += (_, _) =>
        {
            if (workspace is null || !Choices.IsEnabled) return;
            try
            {
                workspace.RemoveFromStart(input, sessionId);
                RefreshLists();
            }
            catch (Exception ex) { workspace.ReportWorkspaceError(ex); }
        };
        button.ContextMenu = new ContextMenu { Items = { remove } };
        button.Click += async (_, _) => await OpenAsync(open);
        list.Children.Add(button);
    }

    private async Task OpenAsync(Func<Task> open)
    {
        if (workspace is null || !Choices.IsEnabled) return;
        opening = true;
        UpdateState();
        try
        {
            await open();
        }
        catch (Exception ex) { workspace.ReportWorkspaceError(ex); }
        finally
        {
            opening = false;
            UpdateState();
        }
    }

    private void Continue(object? sender, RoutedEventArgs e) => enter?.Invoke();
    private async void OpenBinary(object? sender, RoutedEventArgs e) => await OpenAsync(() => workspace!.OpenCommand.ExecuteAsync(null));
    private async void OpenRaw(object? sender, RoutedEventArgs e) => await OpenAsync(() => workspace!.OpenRawCommand.ExecuteAsync(null));
    private async void OpenAssembler(object? sender, RoutedEventArgs e) => await OpenAsync(() => workspace!.OpenAssemblerCommand.ExecuteAsync(null));
    private async void OpenProject(object? sender, RoutedEventArgs e) => await OpenAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a Reko project",
            FileTypeFilter = [new FilePickerFileType("Reko project") { Patterns = ["*.dcproject"] }]
        });
        if (files.Count > 0 && IsVisible)
            await workspace!.OpenDroppedFileAsync(files[0].TryGetLocalPath()
                ?? throw new InvalidOperationException("Only local project files can be opened."));
    });
}
