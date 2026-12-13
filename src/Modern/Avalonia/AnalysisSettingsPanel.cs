using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// Both dialogs render the choices from the host. A missing key leaves that setting to the loader.
internal sealed class AnalysisSettingsPanel : StackPanel
{
    private readonly Dictionary<string, ComboBox> editors = [];

    public AnalysisSettingsPanel()
    {
        Spacing = 6;
    }

    public Dictionary<string, string> Values => editors
        .Where(pair => pair.Value.SelectedItem is OptionChoice)
        .ToDictionary(pair => pair.Key, pair => ((OptionChoice)pair.Value.SelectedItem!).Value);

    public void ShowOptions(IReadOnlyList<AnalysisSetting>? settings, IReadOnlyDictionary<string, string>? current = null,
        IReadOnlyList<ProcessorModel>? models = null)
    {
        Children.Clear();
        editors.Clear();
        IsVisible = settings is { Count: > 0 };
        if (settings is null) return;
        if (models is { Count: > 0 })
        {
            var presets = new ComboBox
            {
                ItemsSource = models.Select(model => model.Name).ToArray(),
                PlaceholderText = "Choose a model preset", HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationPropertiesHelper.SetName(presets, "Processor model preset");
            presets.SelectionChanged += (_, _) =>
            {
                if (presets.SelectedIndex < 0) return;
                foreach (var (name, value) in models[presets.SelectedIndex].Values)
                    if (editors.TryGetValue(name, out var editor))
                        editor.SelectedItem = editor.Items.OfType<OptionChoice>().FirstOrDefault(choice => choice.Value == value);
            };
            Children.Add(presets);
        }
        foreach (var setting in settings)
        {
            var editor = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new object[] { "Loader default" }.Concat(setting.Choices).ToArray(),
                ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<object>((item, _) =>
                    new TextBlock { Text = item is OptionChoice choice ? choice.Label : item.ToString() }),
                SelectedIndex = 0, [ToolTip.TipProperty] = setting.Description
            };
            editors.Add(setting.Name, editor);
            AutomationPropertiesHelper.SetName(editor, setting.Label);
            var description = new TextBlock { TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
            editor.SelectionChanged += (_, _) =>
            {
                description.Text = (editor.SelectedItem as OptionChoice)?.Description;
                description.IsVisible = !string.IsNullOrEmpty(description.Text);
            };
            description.IsVisible = false;
            if (current?.TryGetValue(setting.Name, out var value) == true
                && setting.Choices.FirstOrDefault(choice => choice.Value == value) is { } selected)
                editor.SelectedItem = selected;
            Children.Add(new TextBlock { Text = setting.Label });
            Children.Add(editor);
            Children.Add(description);
        }
    }
}
