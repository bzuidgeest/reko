using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace Reko.Modern.Avalonia;

// Shared by the templates of all open and newly created dock panes.
public sealed class PaneShortcut : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    internal static readonly Dictionary<string, PaneShortcut> All = [];
    internal string Scope { get; }
    internal string Label { get; }
    internal string Default { get; }
    private KeyGesture gesture;
    public KeyGesture Gesture { get => gesture; internal set => SetProperty(ref gesture, value); }

    private PaneShortcut(string id, string scope, string label, string initial)
    {
        All.Add(id, this);
        Scope = scope;
        Label = label;
        Default = initial;
        gesture = KeyGesture.Parse(initial);
    }

    public static PaneShortcut GraphOpen { get; } = new(nameof(GraphOpen), "Call graph", "Open procedure", "Enter");
    public static PaneShortcut GraphFollow { get; } = new(nameof(GraphFollow), "Call hierarchy", "Follow procedure", "Enter");
    public static PaneShortcut ProjectOpen { get; } = new(nameof(ProjectOpen), "Project browser", "Open", "Enter");
    public static PaneShortcut ProjectRemove { get; } = new(nameof(ProjectRemove), "Project browser", "Remove from project", "Delete");
    public static PaneShortcut ProjectProperties { get; } = new(nameof(ProjectProperties), "Project browser", "Properties", "Alt+Enter");
    public static PaneShortcut ProcedureOpen { get; } = new(nameof(ProcedureOpen), "Procedures", "Open procedure", "Enter");
    public static PaneShortcut Search { get; } = new(nameof(Search), "Search box", "Search", "Enter");
    public static PaneShortcut SearchOpen { get; } = new(nameof(SearchOpen), "Find results", "Open result", "Enter");
    public static PaneShortcut DiagnosticOpen { get; } = new(nameof(DiagnosticOpen), "Diagnostics", "Navigate", "Enter");
    public static PaneShortcut DiagnosticCopy { get; } = new(nameof(DiagnosticCopy), "Diagnostics", "Copy", "Ctrl+C");
    public static PaneShortcut DiagnosticSelect { get; } = new(nameof(DiagnosticSelect), "Diagnostics", "Select all", "Ctrl+A");
    public static PaneShortcut MemoryGo { get; } = new(nameof(MemoryGo), "Memory address", "Go to address", "Enter");
    public static PaneShortcut MemoryCopy { get; } = new(nameof(MemoryCopy), "Memory", "Copy", "Ctrl+C");
    public static PaneShortcut MarkType { get; } = new(nameof(MarkType), "Memory", "Mark type", "Ctrl+T");
    public static PaneShortcut EditAnnotation { get; } = new(nameof(EditAnnotation), "Disassembly", "Edit annotation", "Ctrl+Shift+A");
    public static PaneShortcut CopyInstruction { get; } = new(nameof(CopyInstruction), "Disassembly", "Copy instruction", "Ctrl+C");
    public static PaneShortcut ImportOpen { get; } = new(nameof(ImportOpen), "Imports", "Go to address", "Enter");
    public static PaneShortcut FileSave { get; } = new(nameof(FileSave), "Text editor", "Save file", "Ctrl+S");
    public static PaneShortcut CodeGo { get; } = new(nameof(CodeGo), "Code address", "Go to address", "Enter");
}

public partial class MainWindow
{
    private Dictionary<string, string> shortcuts;
    private readonly Dictionary<string, string> defaults = [];
    private readonly Dictionary<string, string> labels = [];

    private void ApplyShortcuts()
    {
        KeyBindings.Clear();
        labels.Clear();
        foreach (var (id, pane) in PaneShortcut.All)
        {
            defaults[id] = pane.Default;
            labels[id] = $"{pane.Scope} / {pane.Label}";
            var gesture = shortcuts.GetValueOrDefault(id, pane.Default);
            pane.Gesture = gesture.Length > 0 ? KeyGesture.Parse(gesture) : new KeyGesture(Key.None);
        }
        foreach (var group in CommandsMenu.Items.OfType<MenuItem>())
        foreach (var item in group.Items.OfType<MenuItem>().Where(item => item.Tag is string))
        {
            string id = (string) item.Tag!;
            defaults.TryAdd(id, item.InputGesture?.ToString() ?? "");
            var gesture = shortcuts.GetValueOrDefault(id, defaults[id]);
            item.InputGesture = gesture.Length > 0 ? KeyGesture.Parse(gesture) : null;
            if (labels.ContainsKey(id)) continue;
            var caption = id == "NextPhase" ? "Next phase" : item.Header?.ToString();
            labels[id] = $"{group.Header} / {caption}".Replace("_", "").TrimEnd('.');
            if (item.InputGesture is null) continue;
            var binding = new KeyBinding { Gesture = item.InputGesture };
            if (item.CommandParameter is { } parameter) binding.CommandParameter = parameter;
            binding[!KeyBinding.CommandProperty] = item[!MenuItem.CommandProperty];
            KeyBindings.Add(binding);
        }
        UpdateToolbarTips();
    }

    private void UpdateToolbarTips()
    {
        foreach (var button in MainToolbar.Children.OfType<Button>())
        {
            var id = (string) button.Tag!;
            var action = id == "NextPhase" && model is not null
                ? model.NextPhaseText.Replace("_", "")
                : global::Avalonia.Automation.AutomationProperties.GetName(button);
            var gesture = shortcuts.GetValueOrDefault(id, defaults[id]);
            ToolTip.SetTip(button, gesture.Length == 0 ? action : $"{action} ({gesture})");
        }
    }

    private async void BindingsClicked(object? sender, RoutedEventArgs e)
    {
        var result = await new KeyBindingsDialog(labels, defaults, shortcuts).ShowDialog<Dictionary<string, string>?>(this);
        if (result is null) return;
        shortcuts = result;
        ApplyShortcuts();
        SaveAppearance();
    }
}

internal sealed class KeyBindingsDialog : DialogBase
{
    public KeyBindingsDialog(Dictionary<string, string> labels, Dictionary<string, string> defaults,
        Dictionary<string, string> current) : base("Key bindings", 560, 510)
    {
        var edits = new Dictionary<string, string>(current);
        string Scope(string id) => PaneShortcut.All.GetValueOrDefault(id)?.Scope ?? "Any window";
        var scopes = new ComboBox
        {
            ItemsSource = labels.Keys.Select(Scope).Distinct().Order().Prepend("All windows").ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationPropertiesHelper.SetName(scopes, "Window scope");
        var filter = new TextBox { PlaceholderText = "Filter commands" };
        var commands = new ListBox { Height = 210 };
        var shortcut = new TextBox { Name = "Shortcut", IsReadOnly = true, PlaceholderText = "Press a shortcut" };
        var message = new TextBlock();
        var clear = new Button { Content = "Remove" };
        var reset = new Button { Content = "Reset all" };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        AutomationPropertiesHelper.SetName(filter, "Command filter");
        AutomationPropertiesHelper.SetName(commands, "Commands");
        AutomationPropertiesHelper.SetName(shortcut, "Shortcut");
        string[] ids = [];
        string? Selected() => commands.SelectedIndex >= 0 && commands.SelectedIndex < ids.Length ? ids[commands.SelectedIndex] : null;
        string Gesture(string id) => edits.GetValueOrDefault(id, defaults[id]);
        void Populate(string? selected)
        {
            var next = labels.Keys.Where(id => scopes.SelectedIndex == 0 || Equals(scopes.SelectedItem, Scope(id)))
                .Where(id => labels[id].Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase))
                .OrderBy(id => labels[id]).ToArray();
            commands.SelectedIndex = -1;
            ids = next;
            commands.ItemsSource = ids.Select(id => $"{labels[id]}    {Gesture(id)}").ToArray();
            if (ids.Length > 0) commands.SelectedIndex = Math.Max(0, Array.IndexOf(ids, selected));
        }
        commands.SelectionChanged += (_, _) =>
        {
            var selected = Selected();
            clear.IsEnabled = shortcut.IsEnabled = selected is not null;
            shortcut.Text = selected is null ? "" : Gesture(selected);
            message.Text = "";
        };
        scopes.SelectionChanged += (_, _) => Populate(null);
        filter.TextChanged += (_, _) => Populate(Selected());
        shortcut.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (Selected() is not { } id || e.Key is Key.Tab or Key.Escape or Key.LeftCtrl or Key.RightCtrl
                or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            e.Handled = true;
            if (e.KeyModifiers == KeyModifiers.None && e.Key is < Key.F1 or > Key.F24
                && !(PaneShortcut.All.ContainsKey(id) && e.Key is Key.Enter or Key.Delete))
            {
                message.Text = "Use a modifier or a function key.";
                return;
            }
            var gesture = new KeyGesture(e.Key, e.KeyModifiers).ToString();
            var conflict = labels.Keys.FirstOrDefault(other => other != id && Scope(other) == Scope(id) && Gesture(other) == gesture);
            if (conflict is not null)
            {
                message.Text = $"Already assigned to {labels[conflict]}.";
                return;
            }
            edits[id] = gesture;
            Populate(id);
        }, RoutingStrategies.Tunnel);
        clear.Click += (_, _) => { if (Selected() is { } id) { edits[id] = ""; Populate(id); } };
        reset.Click += (_, _) => { edits.Clear(); Populate(Selected()); };
        ok.Click += (_, _) => Close(edits);
        cancel.Click += (_, _) => Close(null);
        Content = new ScrollViewer { Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 9, Children =
            {
                scopes, filter, commands, shortcut, message, Buttons(clear, reset, ok, cancel)
            }
        }};
        Populate(null);
    }
}
