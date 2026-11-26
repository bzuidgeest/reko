using Avalonia;
using Avalonia.Controls;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

internal sealed class RawImageDialog : Window
{
    public RawImageDialog(FormatCatalog catalog)
    {
        Title = "Open raw image";
        Width = 480;
        Height = 510;
        CanResize = false;
        var architecture = new ComboBox
        {
            ItemsSource = catalog.Architectures,
            SelectedItem = catalog.Architectures.FirstOrDefault(name => name == "x86-protected-64") ?? catalog.Architectures.FirstOrDefault(),
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var platform = new ComboBox
        {
            ItemsSource = catalog.Platforms,
            SelectedItem = catalog.Platforms.FirstOrDefault(name => name == "elf-neutral") ?? catalog.Platforms.FirstOrDefault(),
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var load = new TextBox { Text = "00400000" };
        var entry = new TextBox { Text = "00400000" };
        var open = new Button { Content = "Open" };
        var error = new TextBlock();
        open.Click += (_, _) =>
        {
            if (architecture.SelectedItem is string arch && platform.SelectedItem is string environment)
                Close(new RawImageOptions(arch, environment, load.Text ?? "", entry.Text ?? ""));
            else
                error.Text = "Choose an architecture and platform.";
        };
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Architecture" }, architecture,
                new TextBlock { Text = "Platform" }, platform,
                new TextBlock { Text = "Load address" }, load,
                new TextBlock { Text = "Entry point" }, entry, open, error
            }
        };
    }
}
