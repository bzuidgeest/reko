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
        CanResize = true;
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
        var processorOptions = new AnalysisSettingsPanel();
        var platformOptions = new AnalysisSettingsPanel();
        void ChangeProcessor()
        {
            var settings = catalog.ProcessorSettings?.GetValueOrDefault(architecture.SelectedItem as string ?? "");
            processorOptions.ShowOptions(settings?.Options, models: settings?.Models);
        }
        void ChangePlatform() =>
            platformOptions.ShowOptions(catalog.PlatformSettings?.GetValueOrDefault(platform.SelectedItem as string ?? ""));
        architecture.SelectionChanged += (_, _) => ChangeProcessor();
        platform.SelectionChanged += (_, _) => ChangePlatform();
        ChangeProcessor();
        ChangePlatform();
        var load = new TextBox { Text = "00400000" };
        var entry = new TextBox { Text = "00400000" };
        var open = new Button { Content = "Open" };
        var error = new TextBlock();
        open.Click += (_, _) =>
        {
            if (architecture.SelectedItem is string arch && platform.SelectedItem is string environment)
                Close(new RawImageOptions(arch, environment, load.Text ?? "", entry.Text ?? "",
                    processorOptions.Values, platformOptions.Values));
            else
                error.Text = "Choose an architecture and platform.";
        };
        var panel = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Architecture" }, architecture, processorOptions,
                new TextBlock { Text = "Platform" }, platform, platformOptions,
                new TextBlock { Text = "Load address" }, load,
                new TextBlock { Text = "Entry point" }, entry, open, error
            }
        };
        Content = new ScrollViewer { Content = panel };
    }
}
