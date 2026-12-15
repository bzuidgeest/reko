using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Reko.Modern.Client;
using Reko.Modern.Protocol;
using Avalonia.Input;

namespace Reko.Modern.Avalonia;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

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
            var preferences = new WorkspacePreferences(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Reko", "Modern", "workspace.json"));
            var window = new MainWindow(preferences);
            window.StartupMessage.IsVisible = true;
            var lifetime = new CancellationTokenSource();
            MainViewModel? model = null;
            window.Opened += async (_, _) =>
            {
                try
                {
                    var client = await SharedHost.ConnectAsync(lifetime.Token);
                    if (lifetime.IsCancellationRequested) return;
                    model = new MainViewModel(client, window.ChooseBinaryAsync, window.ChooseRawOptionsAsync,
                        window.ChooseProjectPathAsync, preferences, new WindowDialogs(window));
                    window.DataContext = model;
                    window.StartupMessage.IsVisible = false;
                    await model.ConnectAsync();
                    if (!SharedHost.Explicit && model.IsConnected && window.IsVisible)
                        await window.PickProjectAsync();
                }
                catch (Exception) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    window.StartupMessage.Text = $"Cannot connect to Reko. {ex.Message}";
                    window.StartupMessage.IsVisible = true;
                }
            };
            window.Closed += (_, _) =>
            {
                lifetime.Cancel();
                model?.Dispose();
                lifetime.Dispose();
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
