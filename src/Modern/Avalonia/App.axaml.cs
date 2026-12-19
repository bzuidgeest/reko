using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Reko.Modern.Client;
using Reko.Modern.Protocol;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Reko.Modern.Avalonia;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    private void ProjectContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: ProjectNode node } control ||
            !node.Kind.StartsWith("Signature") || control.FindAncestorOfType<TreeView>() is not { DataContext: ProjectTool tool } tree)
            return;
        e.Handled = true;
        tree.SelectedItem = node;
        var menu = new ContextMenu();
        foreach (var (title, run) in tool.Workspace.LibraryActions(node))
        {
            var item = new MenuItem { Header = title };
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
        menu.Open(control);
    }

    private async void OpenItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        var command = (sender as Control)?.DataContext switch
        {
            ProjectTool tool => tool.Workspace.OpenProjectNodeCommand,
            ProceduresTool tool => tool.Workspace.NavigateProcedureCommand,
            SearchTool tool => tool.Workspace.OpenSearchResultCommand,
            ResourcesTool tool => tool.Workspace.OpenResourceCommand,
            CallBranch branch => branch.NavigateCommand,
            CallGraphTool tool => tool.Workspace.OpenCallGraphProcedureCommand,
            DiagnosticsTool tool => tool.Workspace.NavigateDiagnosticCommand,
            ImportsDocument document => document.NavigateCommand,
            _ => null
        };
        if (command?.CanExecute(null) == true)
        {
            e.Handled = true;
            await command.ExecuteAsync(null);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Only a successful handoff replaces the start window as the main window.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var preferences = new WorkspacePreferences(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Reko", "Modern", "workspace.json"));
            var window = new MainWindow(preferences);
            var start = SharedHost.Explicit ? null : new StartWindow();
            Window first = (Window?) start ?? window;
            var message = start?.Message ?? window.StartupMessage;
            message.IsVisible = true;
            var lifetime = new CancellationTokenSource();
            MainViewModel? model = null;
            var dialogs = new WindowDialogs(first);
            first.Opened += async (_, _) =>
            {
                try
                {
                    var client = await SharedHost.ConnectAsync(lifetime.Token);
                    if (lifetime.IsCancellationRequested) return;
                    model = new MainViewModel(client,
                        () => dialogs.ChooseOpenFileAsync("Open a binary or Reko project"),
                        catalog => new RawImageDialog(catalog).ShowDialog<RawImageOptions?>(desktop.MainWindow!),
                        name => dialogs.ChooseSaveFileAsync("Save Reko project", "dcproject", name), preferences, dialogs);
                    window.DataContext = model;
                    await model.ConnectAsync();
                    if (lifetime.IsCancellationRequested) return;
                    if (start is null)
                        message.IsVisible = false;
                    else
                        start.Attach(model, () =>
                        {
                            dialogs.SetOwner(window);
                            desktop.MainWindow = window;
                            window.Show();
                            start.Close();
                        });
                }
                catch (Exception) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    message.Text = $"Cannot connect to Reko. {ex.Message}";
                }
            };
            if (start is not null)
                start.Closed += (_, _) =>
                {
                    if (desktop.MainWindow == start) window.Close();
                };
            window.Closed += (_, _) =>
            {
                lifetime.Cancel();
                model?.Dispose();
                lifetime.Dispose();
            };
            desktop.MainWindow = first;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
