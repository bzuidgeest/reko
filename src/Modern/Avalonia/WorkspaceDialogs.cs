using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record ProgramPropertiesEdit(string Platform, string? OutputFilePolicy, IReadOnlyList<string> Heuristics,
    bool OnLoadScriptEnabled, string? OnLoadScript,
    IReadOnlyDictionary<string, string>? ProcessorOptions = null, IReadOnlyDictionary<string, string>? PlatformOptions = null,
    AssemblyOutputOptions? AssemblyOutput = null);

public enum ConfirmResult { Yes, No, Cancel }

public sealed record ProcedureEdit(string Name, string? Signature, bool Decompile, bool Allocator, bool Terminates,
    bool IsAlloca, string? VarargsParser);

public interface IWorkspaceDialogs
{
    Task<string?> SelectArchiveMemberAsync(string title, ArchiveItem[] entries);
    Task<SymbolSelection?> SelectSymbolsAsync(SymbolCatalog catalog, Func<string, Task<SymbolProvider[]>> inspect);
    Task EditStructureAsync(Func<StructureDraft, Task<StructurePreview>> preview);
    Task EditSegmentAsync(MemoryRegionInfo? segment, string architecture, FormatCatalog catalog);
    Task<string?> ChooseOpenFileAsync(string title);
    Task<string?> ChooseFolderAsync(string title) => PromptAsync(title, "Absolute folder path", "");
    Task<string?> ChooseSaveFileAsync(string title, string extension, string suggestedName);
    Task<string?> PromptAsync(string title, string label, string initial);
    Task<string?> MarkTypeAsync(string hint, Func<string, Task<DeclarationCheck>> check);
    Task<string?> EditDeclarationAsync(string hint, string? text, Func<string, Task<DeclarationCheck>> check);
    Task<JumpTableEdit?> EditJumpTableAsync(JumpTableInfo info, DiagnosticTarget? hint,
        Func<string, int, int, string?, Task<JumpTableEntry[]>> preview);
    Task<string?> EditCommentAsync(string hint, string? text);
    Task<ConfirmResult> ConfirmAsync(string title, string message);
    Task<ProgramPropertiesEdit?> EditProgramPropertiesAsync(ProgramProperties properties, bool editable);
    Task<IReadOnlyList<RegisterValue>?> EditRegisterValuesAsync(string procedure, RegisterValues values);
    Task<(string Path, string Architecture, string? LoadAddress)?> ChooseAssemblerFileAsync(AssemblerCatalog catalog);
    Task ShowAboutAsync(HostInfo host);
    Task<ProcedureEdit?> EditProcedureAsync(ProcedureUser procedure, Func<string, Task<SignatureCheck>> checkSignature);
    Task<DiagnosticFilter?> FilterDiagnosticsAsync(DiagnosticFilter filter);
    Task<string?> ChooseAsync(string title, string label, IReadOnlyList<(string Value, string Title)> items, string? selected);
    Task<bool?> AskFlagAsync(string title, string label, bool value);
    Task SetClipboardTextAsync(string text);
    Task<StringSearchOptions?> FindStringsAsync(IReadOnlyList<string> recentAreas, IReadOnlyList<MemoryRegionInfo> segments,
        Func<string, Task<SearchAreaCheck>> checkArea);
}

public sealed class WindowDialogs(Window owner) : IWorkspaceDialogs
{
    internal void SetOwner(Window window) => owner = window;
    public Task<string?> SelectArchiveMemberAsync(string title, ArchiveItem[] entries) =>
        new ArchiveDialog(title, entries).ShowDialog<string?>(owner);

    public Task<SymbolSelection?> SelectSymbolsAsync(SymbolCatalog catalog, Func<string, Task<SymbolProvider[]>> inspect) =>
        new SymbolDialog(catalog, inspect).ShowDialog<SymbolSelection?>(owner);

    public Task EditStructureAsync(Func<StructureDraft, Task<StructurePreview>> preview) =>
        new StructureDialog(preview).ShowDialog(owner);

    public Task EditSegmentAsync(MemoryRegionInfo? segment, string architecture, FormatCatalog catalog) =>
        new SegmentDialog(segment, architecture, catalog).ShowDialog(owner);

    public async Task<string?> ChooseFolderAsync(string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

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

    public Task<string?> MarkTypeAsync(string hint, Func<string, Task<DeclarationCheck>> check) =>
        new DeclarationDialog(hint, null, check, "Mark type").ShowDialog<string?>(owner);

    public Task<string?> EditDeclarationAsync(string hint, string? text, Func<string, Task<DeclarationCheck>> check) =>
        new DeclarationDialog(hint, text, check).ShowDialog<string?>(owner);

    public Task<StringSearchOptions?> FindStringsAsync(IReadOnlyList<string> recentAreas, IReadOnlyList<MemoryRegionInfo> segments,
        Func<string, Task<SearchAreaCheck>> checkArea) =>
        new FindStringsDialog(recentAreas, segments, checkArea).ShowDialog<StringSearchOptions?>(owner);

    public Task<JumpTableEdit?> EditJumpTableAsync(JumpTableInfo info, DiagnosticTarget? hint,
        Func<string, int, int, string?, Task<JumpTableEntry[]>> preview) =>
        new JumpTableDialog(info, hint, preview).ShowDialog<JumpTableEdit?>(owner);

    public Task<string?> EditCommentAsync(string hint, string? text) =>
        new CommentDialog(hint, text).ShowDialog<string?>(owner);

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

    public Task<DiagnosticFilter?> FilterDiagnosticsAsync(DiagnosticFilter filter) =>
        new DiagnosticFilterDialog(filter).ShowDialog<DiagnosticFilter?>(owner);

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

internal sealed class DiagnosticFilterDialog : DialogBase
{
    public DiagnosticFilterDialog(DiagnosticFilter filter) : base("Filter diagnostics", 340, 220)
    {
        var errors = new CheckBox { Content = "Errors", IsChecked = filter.Errors };
        var warnings = new CheckBox { Content = "Warnings", IsChecked = filter.Warnings };
        var info = new CheckBox { Content = "Information", IsChecked = filter.Information };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close(new DiagnosticFilter(errors.IsChecked == true, warnings.IsChecked == true, info.IsChecked == true));
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 8, Children = { errors, warnings, info, Buttons(ok, cancel) } };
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

// The Forms declaration form: the text turns red while it is neither a declaration nor a name.
internal sealed class DeclarationDialog : DialogBase
{
    public DeclarationDialog(string hint, string? initial, Func<string, Task<DeclarationCheck>> check,
        string title = "Edit declaration") : base(title, 620, 200)
    {
        var text = new TextBox { Text = initial ?? "", Name = "DeclarationText", FontFamily = new global::Avalonia.Media.FontFamily("monospace") };
        AutomationPropertiesHelper.SetName(text, hint);
        var status = new TextBlock { Opacity = 0.8, Name = "DeclarationStatus", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        var ok = new Button { Content = "OK", IsDefault = true, IsEnabled = initial is not null };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var generation = 0;
        text.TextChanged += async (_, _) =>
        {
            var current = ++generation;
            ok.IsEnabled = false;
            DeclarationCheck result;
            try { result = await check(text.Text ?? ""); }
            catch (Exception ex) { result = new(false, "", null, ex.Message); }
            if (current != generation) return;
            text.Foreground = result.Valid ? null : global::Avalonia.Media.Brushes.Red;
            status.Text = result.Valid ? $"{result.Kind}: {result.Name}" : result.Error;
            ok.IsEnabled = result.Valid;
        };
        ok.Click += (_, _) => Close(text.Text ?? "");
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 10,
            Children = { new TextBlock { Text = hint }, text, status, Buttons(ok, cancel) }
        };
        Opened += (_, _) => { text.Focus(); text.SelectAll(); };
    }
}

// The Forms comment form: Shift+Enter inserts a line break, Enter accepts and Escape cancels.
internal sealed class CommentDialog : DialogBase
{
    public CommentDialog(string hint, string? initial) : base("Edit comment", 560, 260)
    {
        var text = new TextBox { Text = initial ?? "", Name = "CommentText", AcceptsReturn = false, Height = 110,
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        AutomationPropertiesHelper.SetName(text, hint);
        text.KeyDown += (_, e) =>
        {
            if (e.Key == global::Avalonia.Input.Key.Enter && e.KeyModifiers.HasFlag(global::Avalonia.Input.KeyModifiers.Shift))
            {
                var caret = text.CaretIndex;
                text.Text = (text.Text ?? "").Insert(caret, Environment.NewLine);
                text.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
            }
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close(text.Text ?? "");
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 10,
            Children = { new TextBlock { Text = hint + "  (Shift+Enter for a new line; empty removes the comment)" }, text, Buttons(ok, cancel) }
        };
        Opened += (_, _) => { text.Focus(); text.SelectAll(); };
    }
}

// The Forms Find strings dialog: character size, string layout, minimum length and a most-recently-used search area list.
internal sealed class FindStringsDialog : DialogBase
{
    public const string EntireProgram = "Entire program";

    public FindStringsDialog(IReadOnlyList<string> recentAreas, IReadOnlyList<MemoryRegionInfo> segments,
        Func<string, Task<SearchAreaCheck>> checkArea) : base("Find strings", 520, 330)
    {
        var characters = new ComboBox { ItemsSource = new[] { "8 bits (e.g. UTF-8)", "16 bits little endian (e.g. UTF-16LE)",
            "16 bits big endian (e.g. UTF-16BE)" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationPropertiesHelper.SetName(characters, "Character size");
        var layout = new ComboBox { ItemsSource = new[] { "C-style (NUL-delimited)", "8-bit size prefix", "16-bit size prefix",
            "32-bit size prefix" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationPropertiesHelper.SetName(layout, "String kind");
        var length = new NumericUpDown { Minimum = 1, Maximum = 4096, Value = 5, Increment = 1, FormatString = "0" };
        AutomationPropertiesHelper.SetName(length, "Minimum string length");
        var areaItems = new List<string> { EntireProgram };
        areaItems.AddRange(recentAreas.Where(area => !string.IsNullOrWhiteSpace(area)));
        var areas = new ComboBox { ItemsSource = areaItems.ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationPropertiesHelper.SetName(areas, "Search areas");
        var choose = new Button { Content = "..." };
        AutomationPropertiesHelper.SetName(choose, "Choose search areas");
        choose.Click += async (_, _) =>
        {
            var chosen = await new SearchAreaDialog(segments, checkArea).ShowDialog<string?>(this);
            if (string.IsNullOrWhiteSpace(chosen)) return;
            areaItems.Remove(chosen);
            areaItems.Insert(1, chosen);
            areas.ItemsSource = areaItems.ToArray();
            areas.SelectedIndex = 1;
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => Close(new StringSearchOptions((StringCharacters) characters.SelectedIndex, (StringLayoutKind) layout.SelectedIndex,
            (int) (length.Value ?? 5), areas.SelectedIndex <= 0 ? null : areas.SelectedItem as string));
        cancel.Click += (_, _) => Close(null);
        var areaRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        areaRow.Children.Add(areas);
        Grid.SetColumn(choose, 1);
        areaRow.Children.Add(choose);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Character size" }, characters, new TextBlock { Text = "String kind" }, layout,
                new TextBlock { Text = "Minimum length" }, length, new TextBlock { Text = "Search areas" }, areaRow, Buttons(ok, cancel)
            }
        };
    }
}

// The Forms search area dialog: checking segments replaces the free-form text, which accepts segment names and
// [begin-end] or [begin-end) ranges and is validated by the host.
internal sealed class SearchAreaDialog : DialogBase
{
    public SearchAreaDialog(IReadOnlyList<MemoryRegionInfo> segments, Func<string, Task<SearchAreaCheck>> checkArea) : base("Search areas", 560, 440)
    {
        var boxes = segments.Select(segment => new CheckBox { Content = $"{segment.Name}   {segment.Address}   {segment.Access}", Tag = segment }).ToArray();
        var list = new StackPanel { Spacing = 2 };
        foreach (var box in boxes) list.Children.Add(box);
        var text = new TextBox { PlaceholderText = "e.g. .text, [00401000-00401FFF]", Name = "SearchAreaText" };
        AutomationPropertiesHelper.SetName(text, "Free-form search areas");
        var error = new TextBlock { Foreground = global::Avalonia.Media.Brushes.OrangeRed, Name = "SearchAreaError" };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        string? formatted = null;
        var generation = 0;
        var updating = false;
        var clearing = false;
        async Task Check()
        {
            var current = ++generation;
            var result = await checkArea(text.Text ?? "");
            if (current != generation) return;
            formatted = result.Valid ? result.Formatted : null;
            error.Text = result.Error ?? "";
            ok.IsEnabled = result.Valid && !string.IsNullOrEmpty(result.Formatted);
        }
        foreach (var box in boxes)
            box.IsCheckedChanged += async (_, _) =>
            {
                if (clearing) return;
                updating = true;
                text.Text = string.Join(", ", boxes.Where(item => item.IsChecked == true).Select(item => ((MemoryRegionInfo) item.Tag!).Name));
                updating = false;
                await Check();
            };
        text.TextChanged += async (_, _) =>
        {
            if (!updating)
            {
                clearing = true;
                foreach (var box in boxes) box.IsChecked = false;
                clearing = false;
            }
            await Check();
        };
        ok.IsEnabled = false;
        ok.Click += (_, _) => Close(formatted);
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Segments" }, new ScrollViewer { Content = list, Height = 220 },
                new TextBlock { Text = "Or enter segment names and address ranges" }, text, error, Buttons(ok, cancel)
            }
        };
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
        var processorOptions = new AnalysisSettingsPanel { IsEnabled = editable };
        processorOptions.ShowOptions(properties.ProcessorSettings?.Options, properties.ProcessorOptions, properties.ProcessorSettings?.Models);
        var platformOptions = new AnalysisSettingsPanel { IsEnabled = editable };
        void UpdatePlatform()
        {
            if (platform.SelectedItem is string name)
                platformOptions.ShowOptions(properties.PlatformSettings?.GetValueOrDefault(name),
                    name == properties.Platform ? properties.PlatformOptions : null);
        }
        platform.SelectionChanged += (_, _) => UpdatePlatform();
        UpdatePlatform();
        var policies = new[] { ("Separate file per segment", "Segment"), ("Single file per program", "SingleFile") };
        var policy = new ComboBox
        {
            ItemsSource = policies.Select(item => item.Item1).ToArray(),
            SelectedIndex = Array.FindIndex(policies, item => item.Item2 == properties.OutputFilePolicy),
            HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = editable
        };
        AutomationPropertiesHelper.SetName(policy, "Output files");
        var addresses = new CheckBox { Content = "Show addresses", IsChecked = properties.AssemblyOutput?.ShowAddresses == true, IsEnabled = editable };
        var bytes = new CheckBox { Content = "Show instruction bytes", IsChecked = properties.AssemblyOutput?.ShowBytes == true, IsEnabled = editable };
        var canonical = new CheckBox { Content = "Render instructions canonically", IsChecked = properties.AssemblyOutput?.RenderCanonically == true, IsEnabled = editable };
        var heuristics = properties.AvailableHeuristics.Select(item => (item, new CheckBox
        {
            Content = item.Title, IsChecked = properties.Heuristics.Contains(item.Id), IsEnabled = editable,
            [ToolTip.TipProperty] = item.Description
        })).ToArray();
        var runScript = new CheckBox { Content = "Run OllyScript after loading:", IsChecked = properties.OnLoadScriptEnabled };
        var script = new TextBox
        {
            Text = properties.OnLoadScript ?? "", AcceptsReturn = true, MinHeight = 90, FontFamily = "monospace",
            IsEnabled = runScript.IsChecked == true, TextWrapping = global::Avalonia.Media.TextWrapping.NoWrap
        };
        AutomationPropertiesHelper.SetName(script, "On-load script");
        runScript.IsCheckedChanged += (_, _) => script.IsEnabled = runScript.IsChecked == true;
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            Close(new ProgramPropertiesEdit(platform.SelectedItem as string ?? properties.Platform,
                policy.SelectedIndex >= 0 ? policies[policy.SelectedIndex].Item2 : properties.OutputFilePolicy,
                heuristics.Where(item => item.Item2.IsChecked == true).Select(item => item.item.Id).ToArray(),
                runScript.IsChecked == true, string.IsNullOrEmpty(script.Text) ? null : script.Text,
                processorOptions.Values, platformOptions.Values,
                new(addresses.IsChecked == true, bytes.IsChecked == true, canonical.IsChecked == true)));
        };
        cancel.Click += (_, _) => Close(null);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = $"File: {properties.Path}", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = $"Architecture: {properties.ArchitectureDescription} ({properties.Architecture})" });
        panel.Children.Add(processorOptions);
        panel.Children.Add(new TextBlock { Text = "Platform" });
        panel.Children.Add(platform);
        panel.Children.Add(platformOptions);
        panel.Children.Add(new TextBlock { Text = "Output files" });
        panel.Children.Add(policy);
        panel.Children.Add(new TextBlock { Text = "Assembly output", FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        panel.Children.Add(addresses);
        panel.Children.Add(bytes);
        panel.Children.Add(canonical);
        panel.Children.Add(new TextBlock { Text = "Heuristic scanning", FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (var (item, box) in heuristics.Where(item => !item.item.Analysis)) panel.Children.Add(box);
        panel.Children.Add(new TextBlock { Text = "Analysis heuristics", FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        foreach (var (item, box) in heuristics.Where(item => item.item.Analysis)) panel.Children.Add(box);
        panel.Children.Add(runScript);
        panel.Children.Add(script);
        if (!editable)
            panel.Children.Add(new TextBlock { Text = "Only the on-load script can be changed after analysis starts. Save and reopen the project to run it.", Opacity = 0.7 });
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
