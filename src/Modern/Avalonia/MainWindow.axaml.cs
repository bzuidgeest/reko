using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Reko.Modern.Avalonia;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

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
