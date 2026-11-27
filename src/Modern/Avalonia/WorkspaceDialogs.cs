using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record ProgramPropertiesEdit(string Platform, string? OutputFilePolicy, IReadOnlyList<string> Heuristics,
    bool OnLoadScriptEnabled, string? OnLoadScript);

public enum ConfirmResult { Yes, No, Cancel }

public sealed record ProcedureEdit(string Name, string? Signature, bool Decompile, bool Allocator, bool Terminates,
    bool IsAlloca, string? VarargsParser);

public interface IWorkspaceDialogs
{
    Task<string?> ChooseOpenFileAsync(string title);
    Task<string?> ChooseSaveFileAsync(string title, string extension, string suggestedName);
    Task<string?> PromptAsync(string title, string label, string initial);
    Task<ConfirmResult> ConfirmAsync(string title, string message);
    Task<ProgramPropertiesEdit?> EditProgramPropertiesAsync(ProgramProperties properties, bool editable);
    Task<IReadOnlyList<RegisterValue>?> EditRegisterValuesAsync(string procedure, RegisterValues values);
    Task<(string Path, string Architecture, string? LoadAddress)?> ChooseAssemblerFileAsync(AssemblerCatalog catalog);
    Task ShowAboutAsync(HostInfo host);
    Task<ProcedureEdit?> EditProcedureAsync(ProcedureUser procedure, Func<string, Task<SignatureCheck>> checkSignature);
    Task<string?> ChooseAsync(string title, string label, IReadOnlyList<(string Value, string Title)> items, string? selected);
    Task<bool?> AskFlagAsync(string title, string label, bool value);
    Task SetClipboardTextAsync(string text);
}

public sealed class WindowDialogs(Window owner) : IWorkspaceDialogs
{
    public async Task<string?> ChooseOpenFileAsync(string title)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        return files.Count == 0 ? null : files[0].TryGetLocalPath()
            ?? throw new InvalidOperationException("Only local files can be used by this host.");
    }

    public async Task<string?> ChooseSaveFileAsync(string title, string extension, string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            DefaultExtension = extension,
            SuggestedFileName = suggestedName,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(extension) { Patterns = [$"*.{extension}"] }]
        });
        return file is null ? null : file.TryGetLocalPath()
            ?? throw new InvalidOperationException("Only local files can be used by this host.");
    }

    public Task<string?> PromptAsync(string title, string label, string initial) =>
        new PromptDialog(title, label, initial).ShowDialog<string?>(owner);

    public async Task<ConfirmResult> ConfirmAsync(string title, string message) =>
        await new ConfirmDialog(title, message).ShowDialog<ConfirmResult?>(owner) ?? ConfirmResult.Cancel;

    public Task<ProgramPropertiesEdit?> EditProgramPropertiesAsync(ProgramProperties properties, bool editable) =>
        new ProgramPropertiesDialog(properties, editable).ShowDialog<ProgramPropertiesEdit?>(owner);

    public Task<IReadOnlyList<RegisterValue>?> EditRegisterValuesAsync(string procedure, RegisterValues values) =>
        new RegisterValuesDialog(procedure, values).ShowDialog<IReadOnlyList<RegisterValue>?>(owner);

    public async Task<(string Path, string Architecture, string? LoadAddress)?> ChooseAssemblerFileAsync(AssemblerCatalog catalog) =>
        await new AssembleFileDialog(catalog, this).ShowDialog<(string, string, string?)?>(owner);

    public Task ShowAboutAsync(HostInfo host) => new AboutDialog(host).ShowDialog(owner);

    public Task<ProcedureEdit?> EditProcedureAsync(ProcedureUser procedure, Func<string, Task<SignatureCheck>> checkSignature) =>
        new EditProcedureDialog(procedure, checkSignature).ShowDialog<ProcedureEdit?>(owner);

    public Task<string?> ChooseAsync(string title, string label, IReadOnlyList<(string Value, string Title)> items, string? selected) =>
        new ChooseDialog(title, label, items, selected).ShowDialog<string?>(owner);

    public Task<bool?> AskFlagAsync(string title, string label, bool value) =>
        new FlagDialog(title, label, value).ShowDialog<bool?>(owner);

    public async Task SetClipboardTextAsync(string text)
    {
        var clipboard = owner.Clipboard ?? throw new InvalidOperationException("The clipboard is not available.");
        await global::Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
    }
}

// The Windows Forms Edit Procedure dialog; the host validates the signature, whose name replaces the typed name.
internal sealed class EditProcedureDialog : DialogBase
{
    public EditProcedureDialog(ProcedureUser procedure, Func<string, Task<SignatureCheck>> checkSignature) : base("Edit Procedure", 560, 470)
    {
        var name = new TextBox { Text = procedure.Name };
        AutomationPropertiesHelper.SetName(name, "Procedure name");
        var signature = new TextBox { Text = procedure.Signature ?? "", AcceptsReturn = true, MinHeight = 70, FontFamily = "monospace",
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        AutomationPropertiesHelper.SetName(signature, "Procedure signature");
        var status = new TextBlock { TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        var decompile = new CheckBox { Content = "Decompile body of this procedure", IsChecked = procedure.Decompile };
        var allocator = new CheckBox { Content = "Allocates heap memory (like malloc, calloc)", IsChecked = procedure.Allocator };
        var terminates = new CheckBox { Content = "Procedure terminates process or thread", IsChecked = procedure.Terminates };
        var alloca = new CheckBox { Content = "Allocates stack memory (like alloca)", IsChecked = procedure.IsAlloca };
        var varargs = new TextBox { Text = procedure.VarargsParser ?? "" };
        AutomationPropertiesHelper.SetName(varargs, "Varargs format parser");
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var version = 0;
        async void Validate()
        {
            var current = ++version;
            var text = signature.Text?.Trim() ?? "";
            name.IsEnabled = text.Length == 0;
            if (text.Length == 0) { status.Text = ""; ok.IsEnabled = true; return; }
            var check = await checkSignature(text);
            if (current != version) return;
            ok.IsEnabled = check.Valid;
            status.Text = check.Valid ? "" : check.Error ?? "Invalid signature.";
            if (check.Valid && check.Name is { } parsed) name.Text = parsed;
        }
        signature.TextChanged += (_, _) => Validate();
        Opened += (_, _) => Validate();
        ok.Click += (_, _) => Close(new ProcedureEdit(name.Text ?? "", string.IsNullOrWhiteSpace(signature.Text) ? null : signature.Text.Trim(),
            decompile.IsChecked == true, allocator.IsChecked == true, terminates.IsChecked == true, alloca.IsChecked == true,
            string.IsNullOrWhiteSpace(varargs.Text) ? null : varargs.Text.Trim()));
        cancel.Click += (_, _) => Close(null);
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Name:" }, name, new TextBlock { Text = "Signature:" }, signature, status,
                    new TextBlock { Text = "Characteristics", FontWeight = global::Avalonia.Media.FontWeight.SemiBold },
                    decompile, allocator, terminates, alloca,
                    new TextBlock { Text = "Use the following varargs format parser:" }, varargs,
                    new TextBlock { Text = "Characteristics and the decompile flag apply when the project is analyzed again.", Opacity = 0.7,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                    Buttons(ok, cancel)
                }
            }
        };
    }
}

internal sealed class ChooseDialog : DialogBase
{
    public ChooseDialog(string title, string label, IReadOnlyList<(string Value, string Title)> items, string? selected) : base(title, 520, 420)
    {
        var filter = new TextBox { PlaceholderText = "Filter" };
        var list = new ListBox { ItemsSource = items.Select(item => item.Title).ToArray(), Height = 260 };
        AutomationPropertiesHelper.SetName(list, label);
        list.SelectedIndex = items.ToList().FindIndex(item => string.Equals(item.Value, selected, StringComparison.OrdinalIgnoreCase));
        filter.TextChanged += (_, _) =>
        {
            var text = filter.Text ?? "";
            list.ItemsSource = items.Where(item => item.Title.Contains(text, StringComparison.OrdinalIgnoreCase)).Select(item => item.Title).ToArray();
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close(list.SelectedItem is string title ? items.First(item => item.Title == title).Value : null);
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 8, Children = { new TextBlock { Text = label }, filter, list, Buttons(ok, cancel) } };
    }
}

internal sealed class FlagDialog : DialogBase
{
    public FlagDialog(string title, string label, bool value) : base(title, 420, 150)
    {
        var box = new CheckBox { Content = label, IsChecked = value };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close((bool?) (box.IsChecked == true));
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { box, Buttons(ok, cancel) } };
    }
}

internal abstract class DialogBase : Window
{
    protected DialogBase(string title, double width, double height)
    {
        Title = title;
        Width = width;
        Height = height;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    protected static StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons) panel.Children.Add(button);
        return panel;
    }
}

internal sealed class PromptDialog : DialogBase
{
    public PromptDialog(string title, string label, string initial) : base(title, 520, 170)
    {
        var text = new TextBox { Text = initial, Name = "PromptText" };
        AutomationPropertiesHelper.SetName(text, label);
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close(text.Text ?? "");
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 10,
            Children = { new TextBlock { Text = label }, text, Buttons(ok, cancel) }
        };
        Opened += (_, _) => { text.Focus(); text.SelectAll(); };
    }
}

internal sealed class ConfirmDialog : DialogBase
{
    public ConfirmDialog(string title, string message) : base(title, 460, 160)
    {
        var yes = new Button { Content = "Yes", IsDefault = true };
        var no = new Button { Content = "No" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        yes.Click += (_, _) => Close(ConfirmResult.Yes);
        no.Click += (_, _) => Close(ConfirmResult.No);
        cancel.Click += (_, _) => Close(ConfirmResult.Cancel);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 14,
            Children = { new TextBlock { Text = message, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap }, Buttons(yes, no, cancel) }
        };
    }
}

internal sealed class ProgramPropertiesDialog : DialogBase
{
    public ProgramPropertiesDialog(ProgramProperties properties, bool editable) : base($"Program Properties - {properties.Name}", 620, 620)
    {
        var platform = new ComboBox
        {
            ItemsSource = properties.AvailablePlatforms, SelectedItem = properties.Platform,
            HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = editable
        };
        AutomationPropertiesHelper.SetName(platform, "Platform");
        var policies = new[] { ("Separate file per segment", "Segment"), ("Single file per program", "SingleFile") };
        var policy = new ComboBox
        {
            ItemsSource = policies.Select(item => item.Item1).ToArray(),
            SelectedIndex = Array.FindIndex(policies, item => item.Item2 == properties.OutputFilePolicy),
            HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = editable
        };
        AutomationPropertiesHelper.SetName(policy, "Output files");
        var heuristics = properties.AvailableHeuristics.Select(item => (item, new CheckBox
        {
            Content = item.Title, IsChecked = properties.Heuristics.Contains(item.Id), IsEnabled = editable,
            [ToolTip.TipProperty] = item.Description
        })).ToArray();
        var runScript = new CheckBox { Content = "Run OllyScript after loading:", IsChecked = properties.OnLoadScriptEnabled, IsEnabled = editable };
        var script = new TextBox
        {
            Text = properties.OnLoadScript ?? "", AcceptsReturn = true, MinHeight = 90, FontFamily = "monospace",
            IsReadOnly = !editable, TextWrapping = global::Avalonia.Media.TextWrapping.NoWrap
        };
        AutomationPropertiesHelper.SetName(script, "On-load script");
        var ok = new Button { Content = editable ? "OK" : "Close", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsVisible = editable };
        ok.Click += (_, _) =>
        {
            if (!editable) { Close(null); return; }
            Close(new ProgramPropertiesEdit(platform.SelectedItem as string ?? properties.Platform,
                policy.SelectedIndex >= 0 ? policies[policy.SelectedIndex].Item2 : properties.OutputFilePolicy,
                heuristics.Where(item => item.Item2.IsChecked == true).Select(item => item.item.Id).ToArray(),
                runScript.IsChecked == true, string.IsNullOrEmpty(script.Text) ? null : script.Text));
        };
        cancel.Click += (_, _) => Close(null);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = $"File: {properties.Path}", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = $"Architecture: {properties.ArchitectureDescription} ({properties.Architecture})" });
        panel.Children.Add(new TextBlock { Text = "Platform" });
        panel.Children.Add(platform);
        panel.Children.Add(new TextBlock { Text = "Output files" });
        panel.Children.Add(policy);
        panel.Children.Add(new TextBlock { Text = "Heuristic scanning", FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (var (item, box) in heuristics.Where(item => !item.item.Analysis)) panel.Children.Add(box);
        panel.Children.Add(new TextBlock { Text = "Analysis heuristics", FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (var (item, box) in heuristics.Where(item => item.item.Analysis)) panel.Children.Add(box);
        panel.Children.Add(runScript);
        panel.Children.Add(script);
        if (!editable)
            panel.Children.Add(new TextBlock { Text = "Program properties can only be changed before analysis starts.", Opacity = 0.7 });
        panel.Children.Add(Buttons(ok, cancel));
        Content = new ScrollViewer { Content = panel };
    }
}

internal sealed class RegisterValuesDialog : DialogBase
{
    public RegisterValuesDialog(string procedure, RegisterValues values) : base($"Register values {procedure}", 480, 440)
    {
        var rows = new StackPanel { Spacing = 6 };
        void AddRow(RegisterValue? value)
        {
            var register = new ComboBox { ItemsSource = values.Registers, SelectedItem = value?.Register, Width = 170 };
            AutomationPropertiesHelper.SetName(register, "Register");
            var text = new TextBox { Text = value?.Value ?? "", Width = 170, PlaceholderText = "hex value or *" };
            AutomationPropertiesHelper.SetName(text, "Assumed value");
            var remove = new Button { Content = "Remove" };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { register, text, remove } };
            remove.Click += (_, _) => rows.Children.Remove(row);
            rows.Children.Add(row);
        }
        foreach (var value in values.Values) AddRow(value);
        var add = new Button { Content = "Add register" };
        add.Click += (_, _) => AddRow(null);
        var error = new TextBlock { Foreground = global::Avalonia.Media.Brushes.OrangeRed };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            var result = new List<RegisterValue>();
            foreach (var row in rows.Children.OfType<StackPanel>())
            {
                var register = ((ComboBox) row.Children[0]).SelectedItem as string;
                var text = ((TextBox) row.Children[1]).Text?.Trim();
                if (register is null || string.IsNullOrEmpty(text)) { error.Text = "Choose a register and value for every row."; return; }
                result.Add(new RegisterValue(register, text));
            }
            Close((IReadOnlyList<RegisterValue>) result);
        };
        cancel.Click += (_, _) => Close(null);
        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel { [DockPanel.DockProperty] = global::Avalonia.Controls.Dock.Bottom, Spacing = 8, Children = { error, Buttons(add, ok, cancel) } },
                new TextBlock { [DockPanel.DockProperty] = global::Avalonia.Controls.Dock.Top, Text = "Values assumed on entry to the procedure. They take effect when the project is analyzed again.", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                new ScrollViewer { Content = rows }
            }
        };
    }
}

internal sealed class AssembleFileDialog : DialogBase
{
    public AssembleFileDialog(AssemblerCatalog catalog, IWorkspaceDialogs dialogs) : base("Open assembler file", 520, 300)
    {
        var path = new TextBox { PlaceholderText = "Assembly language source file" };
        AutomationPropertiesHelper.SetName(path, "Assembler source file");
        var browse = new Button { Content = "Browse..." };
        browse.Click += async (_, _) => path.Text = await dialogs.ChooseOpenFileAsync("Choose assembler source") ?? path.Text;
        var architecture = new ComboBox
        {
            ItemsSource = catalog.Architectures, SelectedItem = catalog.Architectures.FirstOrDefault(),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationPropertiesHelper.SetName(architecture, "Assembler architecture");
        var address = new TextBox { PlaceholderText = "Default: 0C00:0000 (segmented) or 00100000" };
        AutomationPropertiesHelper.SetName(address, "Load address");
        var error = new TextBlock();
        var ok = new Button { Content = "Assemble", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(path.Text) || architecture.SelectedItem is not string arch)
                error.Text = catalog.Architectures.Count == 0 ? "No configured architecture provides an assembler." : "Choose a file and an architecture.";
            else
                Close(((string, string, string?)?) (path.Text, arch, address.Text));
        };
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "File" },
                new DockPanel { Children = { new Border { [DockPanel.DockProperty] = global::Avalonia.Controls.Dock.Right, Child = browse, Margin = new Thickness(6, 0, 0, 0) }, path } },
                new TextBlock { Text = "Architecture" }, architecture,
                new TextBlock { Text = "Load address" }, address, error, Buttons(ok, cancel)
            }
        };
    }
}

internal sealed class AboutDialog : DialogBase
{
    public AboutDialog(HostInfo host) : base("About Reko Decompiler", 520, 300)
    {
        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true };
        ok.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Reko Decompiler", FontSize = 20, FontWeight = global::Avalonia.Media.FontWeight.SemiBold },
                new TextBlock { Text = $"Engine version {host.EngineVersion ?? "unknown"}" },
                new TextBlock { Text = $"Host protocol {host.ProtocolVersion}; engine at {host.EngineDirectory}", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, Opacity = 0.7 },
                new TextBlock { Text = "Reko Decompiler Copyright (C) 1999-2026 John Källén.\nThis program comes with ABSOLUTELY NO WARRANTY. This is free software, and you are welcome to redistribute it. The Reko project is hosted at https://github.com/uxmal/reko", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                Buttons(ok)
            }
        };
    }
}

internal static class AutomationPropertiesHelper
{
    public static void SetName(Control control, string name) =>
        global::Avalonia.Automation.AutomationProperties.SetName(control, name);
}
