using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record JumpTableEdit(JumpTableDefinition? Table);

internal sealed class JumpTableDialog : DialogBase
{
    public JumpTableDialog(JumpTableInfo info, DiagnosticTarget? hint,
        Func<string, int, int, string?, Task<JumpTableEntry[]>> preview)
        : base($"Jump table for {info.Address}", 640, 590)
    {
        var table = info.Table;
        var address = new TextBox { Text = table?.TableAddress ?? hint?.Vector, PlaceholderText = "Table address" };
        var register = new ComboBox { ItemsSource = info.Registers, SelectedItem = table?.IndexRegister,
            PlaceholderText = "Choose index register", HorizontalAlignment = HorizontalAlignment.Stretch };
        var size = new ComboBox { ItemsSource = new[] { 1, 2, 4, 8 },
            SelectedItem = table?.EntrySize ?? (hint?.Stride is 1 or 2 or 4 or 8 ? hint.Stride.Value : info.PointerSize) };
        var count = new NumericUpDown { Minimum = 1, Maximum = 1024, Value = table?.Destinations.Length ?? 2, FormatString = "0" };
        var basis = new TextBox { PlaceholderText = "Leave empty for absolute pointers" };
        var entries = new ListBox { FontFamily = FontFamily.Parse("monospace"), Height = 190 };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var read = new Button { Content = "Preview" };
        var save = new Button { Content = "Save", IsEnabled = table is not null };
        var remove = new Button { Content = "Remove", IsVisible = table is not null };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var destinations = table?.Destinations;
        entries.ItemsSource = destinations?.Select((target, i) => $"{i,4}   {target}").ToArray();

        var generation = 0;
        void Invalidate()
        {
            ++generation;
            destinations = null;
            entries.ItemsSource = null;
            save.IsEnabled = false;
            message.Text = "Preview the table before saving.";
        }
        address.TextChanging += (_, _) => Invalidate();
        basis.TextChanging += (_, _) => Invalidate();
        size.SelectionChanged += (_, _) => Invalidate();
        count.ValueChanged += (_, _) => Invalidate();
        read.Click += async (_, _) =>
        {
            Invalidate();
            if (size.SelectedItem is not int width || count.Value is not decimal n || n != decimal.Truncate(n))
            {
                message.Text = "Choose a size and a whole number of entries.";
                return;
            }
            var version = generation;
            read.IsEnabled = false;
            try
            {
                var result = await preview(address.Text?.Trim() ?? "", width, (int) n, basis.Text?.Trim());
                if (version != generation) return;
                destinations = result.Select(entry => entry.Address).ToArray();
                entries.ItemsSource = result.Select((entry, i) => $"{i,4}   {entry.Address}   {entry.Instruction}").ToArray();
                save.IsEnabled = true;
                message.Text = "";
            }
            catch (Exception ex) { if (version == generation) message.Text = ex.Message; }
            finally { read.IsEnabled = true; }
        };
        save.Click += (_, _) =>
        {
            if (register.SelectedItem is not string index)
            {
                message.Text = "Choose an index register.";
                return;
            }
            if (destinations is not null && size.SelectedItem is int width)
                Close(new JumpTableEdit(new(address.Text!.Trim(), index, width, destinations)));
        };
        remove.Click += (_, _) => Close(new JumpTableEdit(null));
        cancel.Click += (_, _) => Close(null);

        static Control Field(string label, Control control)
        {
            AutomationPropertiesHelper.SetName(control, label);
            return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, control } };
        }
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 9,
                Children =
                {
                    Field("Table address", address), Field("Index register", register),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children =
                    {
                        Field("Entry size (bytes)", size), Field("Entry count", count), Field("Signed offset base", basis)
                    } },
                    read, Field("Index     Destination     First instruction", entries),
                    message, Buttons(remove, cancel, save)
                }
            }
        };
    }
}
