using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

internal sealed class ArchiveDialog : DialogBase
{
    public ArchiveDialog(string title, ArchiveItem[] entries) : base("Browse archive – " + title, 520, 510)
    {
        static TreeViewItem Node(ArchiveItem item) => new()
        {
            Header = item.Children is null ? $"{item.Name}  ({item.Length:N0} bytes)" : item.Name,
            Tag = item.Fragment,
            ItemsSource = item.Children?.Select(Node).ToArray()
        };
        var tree = new TreeView { ItemsSource = entries.Select(Node).ToArray() };
        AutomationPropertiesHelper.SetName(tree, "Archive entries");
        var ok = new Button { Content = "Open", IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        void Open()
        {
            if (tree.SelectedItem is TreeViewItem { Tag: string fragment }) Close(fragment);
        }
        tree.SelectionChanged += (_, _) => ok.IsEnabled = tree.SelectedItem is TreeViewItem { Tag: string };
        tree.DoubleTapped += (_, _) => Open();
        ok.Click += (_, _) => Open();
        cancel.Click += (_, _) => Close(null);
        var buttons = Buttons(ok, cancel);
        DockPanel.SetDock(buttons, global::Avalonia.Controls.Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(14), Children = { buttons, tree } };
    }
}

public sealed record SymbolSelection(string Path, SymbolProvider? Provider);

internal sealed class SymbolDialog : DialogBase
{
    public SymbolDialog(SymbolCatalog catalog, Func<string, Task<SymbolProvider[]>> inspect)
        : base("Load symbols", 620, 490)
    {
        var path = new TextBox { Name = "SymbolFile" };
        var browse = new Button { Content = "Browse..." };
        var sources = new ListBox { Height = 145, ItemsSource = new[] { "Automatic" }.Concat(
            catalog.Sources.Select(s => $"{s.Name}    {s.Description}")).ToArray(), SelectedIndex = 0 };
        var custom = new CheckBox { Content = "Use a custom source installed on the host" };
        var assembly = new ComboBox { ItemsSource = catalog.Assemblies, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        var classes = new ComboBox { IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var ok = new Button { Content = "OK", IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        AutomationPropertiesHelper.SetName(path, "Symbol file");
        AutomationPropertiesHelper.SetName(sources, "Configured sources");
        AutomationPropertiesHelper.SetName(assembly, "Assembly");
        AutomationPropertiesHelper.SetName(classes, "Symbol source class");
        SymbolProvider[] plugins = [];
        void Update()
        {
            bool usePlugin = custom.IsChecked == true;
            sources.IsEnabled = !usePlugin;
            assembly.IsEnabled = usePlugin;
            classes.IsEnabled = usePlugin && plugins.Length > 0;
            ok.IsEnabled = !string.IsNullOrWhiteSpace(path.Text)
                && (usePlugin ? classes.SelectedIndex >= 0 : sources.SelectedIndex >= 0);
        }
        browse.Click += async (_, _) =>
        {
            try
            {
                if (await new WindowDialogs(this).ChooseOpenFileAsync("Symbol file") is { } file) path.Text = file;
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        assembly.SelectionChanged += async (_, _) =>
        {
            if (assembly.SelectedItem is not string file) return;
            plugins = [];
            classes.ItemsSource = null;
            error.Text = "";
            Update();
            try
            {
                var found = await inspect(file);
                if (!Equals(assembly.SelectedItem, file)) return;
                plugins = found;
                classes.ItemsSource = found.Select(p => p.Name).ToArray();
                if (found.Length > 0) classes.SelectedIndex = 0;
                else error.Text = "No compatible symbol sources found.";
            }
            catch (Exception ex) { if (Equals(assembly.SelectedItem, file)) error.Text = ex.Message; }
            Update();
        };
        path.TextChanged += (_, _) => Update();
        custom.IsCheckedChanged += (_, _) => Update();
        sources.SelectionChanged += (_, _) => Update();
        classes.SelectionChanged += (_, _) => Update();
        ok.Click += (_, _) => Close(new SymbolSelection(path.Text!.Trim(), custom.IsChecked == true
            ? plugins[classes.SelectedIndex] : sources.SelectedIndex == 0 ? null : catalog.Sources[sources.SelectedIndex - 1]));
        cancel.Click += (_, _) => Close(null);
        DockPanel.SetDock(browse, global::Avalonia.Controls.Dock.Right);
        Content = new ScrollViewer { Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8, Children =
            {
                new TextBlock { Text = "Symbol file" }, new DockPanel { Children = { browse, path } },
                new TextBlock { Text = "Symbol source" }, sources, custom, assembly, classes, error, Buttons(ok, cancel)
            }
        }};
    }
}

internal sealed class StructureDialog : DialogBase
{
    public StructureDialog(Func<StructureDraft, Task<StructurePreview>> preview) : base("Structures", 760, 550)
    {
        var name = new TextBox { Name = "StructureName", PlaceholderText = "Structure name" };
        var rows = new StackPanel { Spacing = 4 };
        var text = new TextBox { Name = "StructurePreview", IsReadOnly = true, AcceptsReturn = true, FontFamily = "monospace", Height = 190 };
        AutomationPropertiesHelper.SetName(name, "Structure name");
        AutomationPropertiesHelper.SetName(text, "Declaration preview");
        var add = new Button { Content = "Add field" };
        var close = new Button { Content = "Close", IsCancel = true };
        var fields = new List<Func<StructureField>>();
        int generation = 0;
        async void Refresh()
        {
            int current = ++generation;
            await Task.Delay(100);
            if (current != generation) return;
            try
            {
                var result = await preview(new(name.Text ?? "", fields.Select(read => read()).ToArray()));
                if (current == generation) text.Text = result.Text;
            }
            catch (Exception ex) { if (current == generation) text.Text = ex.Message; }
        }
        const string columns = "100,150,150,*,Auto";
        var header = new Grid { ColumnDefinitions = new(columns), ColumnSpacing = 6 };
        foreach (var caption in new[] { "Offset", "Name", "Data type", "Description" })
            header.Children.Add(new TextBlock { Text = caption, [Grid.ColumnProperty] = header.Children.Count });
        void Add()
        {
            var row = new Grid { ColumnDefinitions = new(columns), ColumnSpacing = 6 };
            TextBox Cell(int column, string title, string initial)
            {
                var box = new TextBox { Text = initial, PlaceholderText = title, [Grid.ColumnProperty] = column };
                AutomationPropertiesHelper.SetName(box, title);
                box.TextChanged += (_, _) => Refresh();
                row.Children.Add(box);
                return box;
            }
            var offset = Cell(0, "Offset", "0x0");
            var field = Cell(1, "Name", "");
            var type = Cell(2, "Data type", "int32");
            var description = Cell(3, "Description", "");
            StructureField Read() => new(offset.Text ?? "", type.Text ?? "", field.Text ?? "", description.Text ?? "");
            fields.Add(Read);
            var remove = new Button { Content = "Remove", [Grid.ColumnProperty] = 4 };
            remove.Click += (_, _) => { fields.Remove(Read); rows.Children.Remove(row); Refresh(); };
            row.Children.Add(remove);
            rows.Children.Add(row);
            Refresh();
        }
        name.TextChanged += (_, _) => Refresh();
        add.Click += (_, _) => Add();
        close.Click += (_, _) => Close();
        Closed += (_, _) => ++generation;
        Content = new ScrollViewer { Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8, Children =
            {
                name, header,
                new ScrollViewer { Content = rows, Height = 150 }, add,
                new TextBlock { Text = "Declaration preview (copy to keep)" }, text, Buttons(close)
            }
        }};
        Add();
    }
}

internal sealed class SegmentDialog : DialogBase
{
    public SegmentDialog(MemoryRegionInfo? segment, string architecture, FormatCatalog catalog)
        : base(segment is null ? "Create segment" : "Edit segment", 480, 470)
    {
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        void Row(string label, Control control)
        {
            AutomationPropertiesHelper.SetName(control, label);
            panel.Children.Add(new DockPanel { Children =
            {
                new TextBlock { Text = label, Width = 135, VerticalAlignment = VerticalAlignment.Center }, control
            }});
        }
        Row("Name", new TextBox { Text = segment?.Name });
        Row("Address", new TextBox { Text = segment?.Address ?? "0" });
        Row("Offset (hex)", new TextBox { Text = "0" });
        Row("Length (hex)", new TextBox { Text = segment?.Length.ToString("X") ?? "0" });
        Row("Architecture", new ComboBox { ItemsSource = new[] { "(None)" }.Concat(catalog.Architectures).ToArray(),
            SelectedItem = architecture, HorizontalAlignment = HorizontalAlignment.Stretch });
        var access = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var mode in new[] { "Read", "Write", "Execute" })
            access.Children.Add(new CheckBox { Content = mode, IsChecked = (segment?.Access ?? "Read").Contains(mode) });
        Row("Access", access);
        panel.Children.Add(new TextBlock { Text = "Preview only. Changes will be discarded when you close this dialog.", TextWrapping = TextWrapping.Wrap });
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => Close();
        panel.Children.Add(Buttons(close));
        Content = new ScrollViewer { Content = panel };
    }
}
