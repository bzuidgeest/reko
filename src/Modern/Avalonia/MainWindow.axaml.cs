using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Reko.Modern.Protocol;
using Avalonia;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Input;
using System.Collections.Specialized;

namespace Reko.Modern.Avalonia;

public partial class MainWindow : Window
{
    private readonly WorkspacePreferences? preferences;
    private MainViewModel? model;
    private string theme = "Dark";

    public MainWindow() : this(null) { }

    public MainWindow(WorkspacePreferences? preferences)
    {
        InitializeComponent();
        this.preferences = preferences;
        if (preferences is not null)
        {
            var data = preferences.Data;
            Width = data.Width;
            Height = data.Height;
            if (data.Maximized) WindowState = WindowState.Maximized;
            SetTheme(data.Theme, save: false);
        }
        paneStyles = preferences?.Data.Styles ?? [];
        shortcuts = preferences?.Data.Shortcuts ?? [];
        ApplyPaneStyles();
        DataContextChanged += OnDataContextChanged;
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
        Closing += (_, _) => SaveWindowPreferences();
        Closed += (_, _) => Application.Current?.Styles.Remove(overrides);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (model is not null)
        {
            model.RecentInputs.CollectionChanged -= RecentInputsChanged;
            model.PropertyChanged -= OnWorkspaceChanged;
        }
        model = DataContext as MainViewModel;
        if (model is not null)
        {
            model.RecentInputs.CollectionChanged += RecentInputsChanged;
            model.PropertyChanged += OnWorkspaceChanged;
        }
        UpdateRecentMenu();
        ApplyShortcuts();
    }

    private void OnWorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.NextPhaseText))
            UpdateToolbarTips();
    }

    private void RecentInputsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateRecentMenu();

    private void UpdateRecentMenu()
    {
        RecentFilesMenu.ItemsSource = model?.RecentInputs.Select(item => new MenuItem
        {
            Header = string.Join(" / ", new[] { item.Path }.Concat(item.Fragments ?? [])),
            Command = model.OpenRecentCommand,
            CommandParameter = item
        }).ToArray() ?? [];
        RecentFilesMenu.IsEnabled = model?.RecentInputs.Count > 0;
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = model is { IsConnected: true, IsBusy: false }
            && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Drop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (model is not { IsConnected: true, IsBusy: false }) return;
        var files = e.DataTransfer.TryGetFiles();
        if (files is null || files.Length == 0) return;
        var path = files[0].TryGetLocalPath();
        if (path is null)
        {
            model.ReportWorkspaceError(new InvalidOperationException("Only local files can be opened by this host."));
            return;
        }
        await model.OpenDroppedFileAsync(path);
    }

    private async void SharedProjectsClicked(object? sender, RoutedEventArgs e) => await PickProjectAsync();

    internal async Task PickProjectAsync()
    {
        if (model is not { IsConnected: true, IsBusy: false }) return;
        var choice = await new ProjectPicker(model).ShowDialog<Guid?>(this);
        if (choice is not { } id || !IsVisible) return;
        if (id == Guid.Empty)
            await model.OpenCommand.ExecuteAsync(null);
        else
            await model.JoinProjectAsync(id);
    }

    private async void StopHostClicked(object? sender, RoutedEventArgs e)
    {
        if (model is not null && await model.ConfirmShutdownAsync()) Close();
    }

    private void ExitClicked(object? sender, RoutedEventArgs e) => Close();
    private void SystemThemeClicked(object? sender, RoutedEventArgs e) => SetTheme("System");
    private void LightThemeClicked(object? sender, RoutedEventArgs e) => SetTheme("Light");
    private void DarkThemeClicked(object? sender, RoutedEventArgs e) => SetTheme("Dark");
    private void SetTheme(string selected, bool save = true)
    {
        var variant = selected switch
        {
            "System" => ThemeVariant.Default,
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => throw new InvalidDataException($"Unknown workspace theme: {selected}")
        };
        theme = selected;
        if (Application.Current is { } app) app.RequestedThemeVariant = variant;
        if (save) SaveWindowPreferences();
    }

    private void SaveWindowPreferences()
    {
        if (preferences is null) return;
        try
        {
            model?.SaveWorkspacePreferences();
            var width = WindowState == WindowState.Normal ? Width : preferences.Data.Width;
            var height = WindowState == WindowState.Normal ? Height : preferences.Data.Height;
            preferences.UpdateWindow(theme, width, height, WindowState == WindowState.Maximized);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (model is not null) model.ReportWorkspaceError(exception);
            else Console.Error.WriteLine($"Saving workspace preferences failed: {exception}");
        }
    }
    public Task<RawImageOptions?> ChooseRawOptionsAsync(FormatCatalog catalog) =>
        new RawImageDialog(catalog).ShowDialog<RawImageOptions?>(this);

    public async Task<string?> ChooseProjectPathAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Reko project as",
            DefaultExtension = "dcproject",
            SuggestedFileName = "project.dcproject",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("Reko project") { Patterns = ["*.dcproject"] }]
        });
        return file is null ? null : file.TryGetLocalPath()
            ?? throw new InvalidOperationException("Only local project files can be saved by this host.");
    }

    public async Task<string?> ChooseBinaryAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open binary for decompilation",
            AllowMultiple = false
        });
        if (files.Count == 0)
            return null;
        return files[0].TryGetLocalPath()
            ?? throw new InvalidOperationException("Only local files can be opened by this host.");
    }
}
