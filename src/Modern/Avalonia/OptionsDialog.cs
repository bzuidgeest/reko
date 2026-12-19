using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record PaneStyle(string? Family = null, int? Size = null, string? Foreground = null, string? Background = null);

public partial class MainWindow
{
    private Dictionary<string, PaneStyle> paneStyles;
    private readonly Styles overrides = new();

    private async void OptionsClicked(object? sender, RoutedEventArgs e)
    {
        SignatureDirectory? directory = null;
        if (model is { IsConnected: true })
        {
            try { directory = await model.GetSignatureDirectoryAsync(); }
            catch (Exception ex) { model.ReportWorkspaceError(ex); }
        }
        var dialog = new OptionsDialog(paneStyles, directory);
        var result = await dialog.ShowDialog<Dictionary<string, PaneStyle>?>(this);
        if (result is null) return;
        if (directory is not null && model is not null && dialog.Folder != (directory.IsDefault ? "" : directory.Path))
            await model.SetSignatureDirectoryAsync(dialog.Folder, directory.Path);
        paneStyles = result;
        ApplyPaneStyles();
        SaveAppearance();
    }

    private void SaveAppearance()
    {
        try { preferences?.UpdateAppearance(paneStyles, shortcuts); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { model?.ReportWorkspaceError(ex); }
    }

    public static readonly global::Avalonia.Data.Converters.IValueConverter IsOpcode =
        new global::Avalonia.Data.Converters.FuncValueConverter<string?, bool>(kind => kind == "mnemonic");

    private void ApplyPaneStyles()
    {
        if (Application.Current is not { } app) return;
        app.Styles.Remove(overrides);
        overrides.Clear();
        void Add(string name, Func<Selector?, Selector> selector)
        {
            if (!paneStyles.TryGetValue(name, out var value)) return;
            var style = new Style(selector);
            if (value.Family is { } family) style.Setters.Add(new Setter(TemplatedControl.FontFamilyProperty, new FontFamily(family)));
            if (value.Size is { } size) style.Setters.Add(new Setter(TemplatedControl.FontSizeProperty, (double) size));
            if (value.Foreground is { } fg) style.Setters.Add(new Setter(
                name == "Opcode" ? TextBlock.ForegroundProperty : TemplatedControl.ForegroundProperty, Brush.Parse(fg)));
            if (value.Background is { } bg) style.Setters.Add(new Setter(
                name == "Opcode" ? TextBlock.BackgroundProperty : TemplatedControl.BackgroundProperty, Brush.Parse(bg)));
            overrides.Add(style);
        }
        Add("Project browser", s => s.OfType<TreeView>().Class("browser"));
        Add("Lists", s => s.OfType<ListBox>().Class("workspace"));
        Add("Disassembly", s => s.OfType<ListBox>().Class("disassembly"));
        Add("Opcode", s => s.OfType<TextBlock>().Class("opcode"));
        Add("Code", s => s.OfType<TextBox>().Class("code"));
        if (paneStyles.Count > 0)
        {
            overrides.Add(new Style(s => s.Is<StyledView>())
            {
                Setters = { new Setter(StyledView.PaletteProperty, paneStyles) }
            });
            app.Styles.Add(overrides);
        }
    }
}

// Custom-drawn views share the same style lifetime as the docked and floating controls.
public abstract class StyledView : Control
{
    // Custom renderers choose foreground brushes at draw time, independently of the themed background.
    protected StyledView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public static readonly StyledProperty<Dictionary<string, PaneStyle>?> PaletteProperty =
        AvaloniaProperty.Register<StyledView, Dictionary<string, PaneStyle>?>("Palette");
    private readonly Dictionary<string, IBrush> colors = [];
    protected Typeface Face { get; private set; } = new("monospace");
    protected double PointSize { get; private set; } = 13;
    protected double LineHeight => PointSize + 5;
    protected double charWidth { get; private set; } = CodeBrushes.Text("0", Brushes.White).Width;
    protected IBrush ColorFor(string key, IBrush fallback) => colors.GetValueOrDefault(key, fallback);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != PaletteProperty) return;
        var styles = GetValue(PaletteProperty) ?? [];
        var pane = styles.GetValueOrDefault(this is CodeViewControl ? "Code" : "Memory");
        Face = new Typeface(pane?.Family ?? "monospace");
        PointSize = pane?.Size ?? 13;
        charWidth = CodeBrushes.Text("0", Brushes.White, PointSize, face: Face).Width;
        colors.Clear();
        foreach (var (name, value) in styles)
        {
            if (value.Foreground is { } fg) colors[name] = Brush.Parse(fg);
            if (value.Background is { } bg) colors[name + " background"] = Brush.Parse(bg);
        }
        InvalidateMeasure();
        InvalidateVisual();
    }
}

internal sealed class OptionsDialog : DialogBase
{
    public string Folder { get; private set; } = "";

    public OptionsDialog(Dictionary<string, PaneStyle> current, SignatureDirectory? directory) : base("Options", 690, 540)
    {
        var edits = new Dictionary<string, PaneStyle>(current);
        string[] names = ["Memory", "Memory code", "Memory data", "Memory unknown", "Memory selection",
            "Disassembly", "Code", "Keyword", "Comment", "Opcode", "Project browser", "Lists"];
        var panes = new ListBox { ItemsSource = names, Width = 185, Height = 355 };
        var font = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var size = new NumericUpDown { Minimum = 8, Maximum = 36, Increment = 1, FormatString = "0" };
        var fg = new TextBox { PlaceholderText = "Theme default" };
        var bg = new TextBox { PlaceholderText = "Theme default" };
        var sample = new TextBlock { Text = "00401000   int value = 42;", Padding = new Thickness(10) };
        var error = new TextBlock();
        var reset = new Button { Content = "Reset all" };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        AutomationPropertiesHelper.SetName(panes, "Window or element");
        AutomationPropertiesHelper.SetName(font, "Font");
        AutomationPropertiesHelper.SetName(size, "Font size");
        AutomationPropertiesHelper.SetName(fg, "Foreground");
        AutomationPropertiesHelper.SetName(bg, "Background");
        bool loading = false;
        void Load()
        {
            if (panes.SelectedItem is not string key) return;
            loading = true;
            var value = edits.GetValueOrDefault(key) ?? new();
            bool text = key is "Code" or "Memory" or "Disassembly" or "Lists" or "Project browser";
            font.IsEnabled = size.IsEnabled = text;
            var families = FontManager.Current.SystemFonts.Select(f => f.Name);
            if (key is "Code" or "Memory")
                families = families.Where(n => n.Contains("Mono", StringComparison.OrdinalIgnoreCase)
                    || n is "Consolas" or "Courier New" or "Menlo");
            font.ItemsSource = new[] { "Default", "monospace" }.Concat(families.Order()).ToArray();
            font.SelectedItem = value.Family ?? "Default";
            size.Value = value.Size;
            fg.Text = value.Foreground;
            bg.Text = value.Background;
            loading = false;
            Preview();
        }
        void Preview()
        {
            if (loading || panes.SelectedItem is not string key) return;
            var family = font.SelectedItem is string name && name != "Default" ? name : null;
            var foreground = fg.Text?.Trim();
            var background = bg.Text?.Trim();
            bool valid = (string.IsNullOrEmpty(foreground) || Color.TryParse(foreground, out _))
                && (string.IsNullOrEmpty(background) || Color.TryParse(background, out _));
            panes.IsEnabled = ok.IsEnabled = valid;
            error.Text = valid ? "" : "Use a color name, #RRGGBB or #AARRGGBB.";
            if (!valid) return;
            var value = new PaneStyle(family, (int?) size.Value, string.IsNullOrEmpty(foreground) ? null : foreground,
                string.IsNullOrEmpty(background) ? null : background);
            if (value == new PaneStyle()) edits.Remove(key);
            else edits[key] = value;
            sample.FontFamily = new FontFamily(family ?? "monospace");
            sample.FontSize = value.Size ?? 13;
            if (value.Foreground is null) sample.ClearValue(TextBlock.ForegroundProperty);
            else sample.Foreground = Brush.Parse(value.Foreground);
            sample.Background = value.Background is null ? Brushes.Transparent : Brush.Parse(value.Background);
        }
        panes.SelectionChanged += (_, _) => Load();
        font.SelectionChanged += (_, _) => Preview();
        size.ValueChanged += (_, _) => Preview();
        fg.TextChanged += (_, _) => Preview();
        bg.TextChanged += (_, _) => Preview();
        reset.Click += (_, _) => { edits.Clear(); Load(); };
        var folder = new TextBox
        {
            Text = directory is { IsDefault: false } ? directory.Path : "",
            PlaceholderText = directory?.Path,
            IsEnabled = directory is not null
        };
        var browse = new Button { Content = "Browse…", IsEnabled = directory is not null };
        browse.Click += async (_, _) => folder.Text = await new WindowDialogs(this).ChooseFolderAsync("Global signature folder") ?? folder.Text;
        var defaults = new Button { Content = "Use default" };
        defaults.Click += (_, _) => { folder.Text = ""; folder.PlaceholderText = "Engine folder / signatures"; };
        var libraries = new StackPanel
        {
            Margin = new Thickness(8, 18), Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Global signature folder" }, folder, Buttons(defaults, browse),
                new TextBlock { Text = "The host searches this folder and its subfolders for .pat and .sig files. Leave it blank to use the signatures folder beside reko.dll.", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Manage local folders and enable or disable files for this project by right-clicking Signatures in the project tree.", TextWrapping = TextWrapping.Wrap }
            }
        };
        ok.Click += (_, _) => { Folder = folder.Text?.Trim() ?? ""; Close(edits); };
        cancel.Click += (_, _) => Close(null);
        var settings = new StackPanel { Spacing = 6, Margin = new Thickness(14, 0, 0, 0), Children =
        {
            new TextBlock { Text = "Font and size" }, font, size, new TextBlock { Text = "Foreground" }, fg,
            new TextBlock { Text = "Background" }, bg, sample, error
        }};
        Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children =
        {
            new TabControl { Items =
            {
                new TabItem { Header = "Fonts and colors", Content = new DockPanel { Children = { panes, settings } } },
                new TabItem { Header = "Signatures", Content = libraries }
            }}, Buttons(reset, ok, cancel)
        }}};
        panes.SelectedIndex = 0;
    }
}
