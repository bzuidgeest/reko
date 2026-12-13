using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record MemoryTarget(string Address, long Offset);

internal static class MemoryBrushes
{
    public static readonly IBrush Code = new SolidColorBrush(Color.FromArgb(0x70, 0xE0, 0x6C, 0x8C));
    public static readonly IBrush Data = new SolidColorBrush(Color.FromArgb(0x70, 0x5C, 0xA8, 0xE0));
    public static readonly IBrush Unknown = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80));
    public static readonly IBrush Selection = new SolidColorBrush(Color.FromArgb(0xA0, 0xE8, 0xC0, 0x30));
    public static readonly IBrush Mark = Brushes.Gold;
    public static string Style(char kind) => kind switch { 'c' => "Memory code", 'd' => "Memory data", _ => "Memory unknown" };
    public static IBrush Kind(char kind) => kind switch { 'c' => Code, 'd' => Data, _ => Unknown };
    public static FormattedText Text(string value, IBrush brush, double size = 13) =>
        new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("monospace"), size, brush);
}

// Forms colors search results by image-map classification (AddressSearchResult.SelectBgColor).
public static class SearchBrushes
{
    public static readonly global::Avalonia.Data.Converters.IValueConverter KindConverter =
        new global::Avalonia.Data.Converters.FuncValueConverter<string?, IBrush>(kind => kind switch
        {
            "code" => MemoryBrushes.Code,
            "data" => MemoryBrushes.Data,
            _ => Brushes.Transparent
        });
}

// Addressed hex/text rows with Forms-style byte range selection; bytes are shaded by host image-map kind.
public sealed class HexViewControl : StyledView
{
    public static readonly StyledProperty<IReadOnlyList<MemoryRow>?> RowsProperty =
        AvaloniaProperty.Register<HexViewControl, IReadOnlyList<MemoryRow>?>(nameof(Rows));
    public static readonly StyledProperty<IReadOnlyList<MemoryLabel>?> LabelsProperty =
        AvaloniaProperty.Register<HexViewControl, IReadOnlyList<MemoryLabel>?>(nameof(Labels));
    public static readonly StyledProperty<int> SelectionStartProperty =
        AvaloniaProperty.Register<HexViewControl, int>(nameof(SelectionStart), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<int> SelectionEndProperty =
        AvaloniaProperty.Register<HexViewControl, int>(nameof(SelectionEnd), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<ICommand?> SelectCommandProperty =
        AvaloniaProperty.Register<HexViewControl, ICommand?>(nameof(SelectCommand));
    public IReadOnlyList<MemoryRow>? Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public IReadOnlyList<MemoryLabel>? Labels { get => GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }
    public int SelectionStart { get => GetValue(SelectionStartProperty); set => SetValue(SelectionStartProperty, value); }
    public int SelectionEnd { get => GetValue(SelectionEndProperty); set => SetValue(SelectionEndProperty, value); }
    public ICommand? SelectCommand { get => GetValue(SelectCommandProperty); set => SetValue(SelectCommandProperty, value); }

    private bool dragging;
    private FormattedText DrawText(string text, IBrush brush) => CodeBrushes.Text(text, brush, PointSize, face: Face);

    static HexViewControl()
    {
        AffectsMeasure<HexViewControl>(RowsProperty, LabelsProperty);
        AffectsRender<HexViewControl>(RowsProperty, LabelsProperty, SelectionStartProperty, SelectionEndProperty);
    }
    public HexViewControl() => Focusable = true;

    private int AddressColumns => (Rows?.Count > 0 ? Rows.Max(row => row.Address.Length) : 8) + 2;
    private double HexX => AddressColumns * charWidth;
    private double TextX => HexX + 16 * 3 * charWidth + charWidth;
    private double LabelX => TextX + 17 * charWidth;
    private int ByteCount => Rows?.Sum(row => row.Bytes.Length) ?? 0;

    protected override Size MeasureOverride(Size availableSize) =>
        new(LabelX + 32 * charWidth, Math.Max(LineHeight, (Rows?.Count ?? 0) * LineHeight));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var foreground = ColorFor("Memory", ActualThemeVariant == global::Avalonia.Styling.ThemeVariant.Light ? Brushes.Black : Brushes.White);
        context.FillRectangle(ColorFor("Memory background", Brushes.Transparent), new Rect(Bounds.Size));
        if (Rows is not { } rows) return;
        var (low, high) = (Math.Min(SelectionStart, SelectionEnd), Math.Max(SelectionStart, SelectionEnd));
        for (var r = 0; r < rows.Count; ++r)
        {
            var row = rows[r];
            var y = r * LineHeight;
            context.DrawText(DrawText(row.Address, foreground), new Point(0, y));
            for (var i = 0; i < row.Bytes.Length; ++i)
            {
                var index = r * 16 + i;
                var hex = new Rect(HexX + i * 3 * charWidth, y, 2 * charWidth, LineHeight);
                var text = new Rect(TextX + i * charWidth, y, charWidth, LineHeight);
                var kind = row.Kinds is { } kinds && i < kinds.Length ? kinds[i] : 'u';
                var selected = index >= low && index <= high && ByteCount > 0;
                var key = selected ? "Memory selection" : MemoryBrushes.Style(kind);
                var ink = ColorFor(key, foreground);
                var brush = ColorFor(key + " background", selected ? MemoryBrushes.Selection : MemoryBrushes.Kind(kind));
                context.FillRectangle(brush, hex);
                context.FillRectangle(brush, text);
                context.DrawText(DrawText(row.Bytes[i].ToString("X2"), ink), hex.TopLeft);
                var character = row.Text is { } decoded && i < decoded.Length ? decoded[i].ToString() : ".";
                context.DrawText(DrawText(character, ink), text.TopLeft);
            }
            var labels = Labels?.Where(label => row.Addresses?.Contains(label.Address) == true).Select(label => label.Name).ToArray();
            if (labels is { Length: > 0 })
                context.DrawText(DrawText(string.Join(", ", labels), Brushes.Orange), new Point(LabelX, y));
        }
    }

    private int HitTest(Point point)
    {
        if (Rows is not { Count: > 0 } rows) return 0;
        var row = Math.Clamp((int) (point.Y / LineHeight), 0, rows.Count - 1);
        var column = point.X >= TextX ? (int) ((point.X - TextX) / charWidth) : (int) ((point.X - HexX) / (3 * charWidth));
        return row * 16 + Math.Clamp(column, 0, rows[row].Bytes.Length - 1);
    }

    private void Select(int start, int end)
    {
        SetCurrentValue(SelectionStartProperty, start);
        SetCurrentValue(SelectionEndProperty, end);
    }

    private void Commit()
    {
        if (SelectCommand?.CanExecute(null) == true) SelectCommand.Execute(null);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || ByteCount == 0) return;
        Focus();
        var index = HitTest(e.GetPosition(this));
        Select(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? SelectionStart : index, index);
        dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragging) SetCurrentValue(SelectionEndProperty, HitTest(e.GetPosition(this)));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!dragging) return;
        dragging = false;
        e.Pointer.Capture(null);
        Commit();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var count = ByteCount;
        if (count == 0) return;
        var delta = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -16, Key.Down => 16, Key.Home => -SelectionEnd, Key.End => count, _ => 0 };
        if (delta == 0) return;
        var end = Math.Clamp(SelectionEnd + delta, 0, count - 1);
        Select(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? SelectionStart : end, end);
        Commit();
        e.Handled = true;
    }
}

// Whole-image overview of code, data and unknown cells (the Forms image map), with the current location marked.
public sealed class ImageMapControl : StyledView
{
    public static readonly StyledProperty<ImageMapView?> MapProperty =
        AvaloniaProperty.Register<ImageMapControl, ImageMapView?>(nameof(Map));
    public static readonly StyledProperty<ICommand?> NavigateCommandProperty =
        AvaloniaProperty.Register<ImageMapControl, ICommand?>(nameof(NavigateCommand));
    public ImageMapView? Map { get => GetValue(MapProperty); set => SetValue(MapProperty, value); }
    public ICommand? NavigateCommand { get => GetValue(NavigateCommandProperty); set => SetValue(NavigateCommandProperty, value); }
    private const double CellWidth = 2, Gap = 8, Height = 34;

    static ImageMapControl()
    {
        AffectsMeasure<ImageMapControl>(MapProperty);
        AffectsRender<ImageMapControl>(MapProperty);
    }
    public ImageMapControl() => Focusable = true;

    private IEnumerable<(ImageMapSegment Segment, double X)> Layout()
    {
        var x = 0.0;
        foreach (var segment in Map?.Segments ?? [])
        {
            yield return (segment, x);
            x += segment.Cells.Length * CellWidth + Gap;
        }
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(100, Layout().Select(item => item.X + item.Segment.Cells.Length * CellWidth).DefaultIfEmpty(0).Max()), Height);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var layout = Layout().ToArray();
        for (var s = 0; s < layout.Length; ++s)
        {
            var (segment, x) = layout[s];
            context.DrawText(MemoryBrushes.Text(segment.Name, Brushes.LightSteelBlue, 10), new Point(x, 0));
            var run = 0;
            for (var i = 1; i <= segment.Cells.Length; ++i)
            {
                if (i < segment.Cells.Length && segment.Cells[i] == segment.Cells[run]) continue;
                context.FillRectangle(ColorFor(MemoryBrushes.Style(segment.Cells[run]) + " background", MemoryBrushes.Kind(segment.Cells[run])), new Rect(x + run * CellWidth, 14, (i - run) * CellWidth, 18));
                run = i;
            }
            if (Map?.MarkSegment == s && Map.MarkCell is { } cell)
                context.FillRectangle(MemoryBrushes.Mark, new Rect(x + cell * CellWidth - 1, 12, 3, 22));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Map is not { } map) return;
        var point = e.GetPosition(this);
        foreach (var (segment, x) in Layout())
        {
            var cell = (long) ((point.X - x) / CellWidth);
            if (cell < 0 || cell >= segment.Cells.Length) continue;
            var target = new MemoryTarget(segment.Address, cell * map.BytesPerCell);
            if (NavigateCommand?.CanExecute(target) == true) NavigateCommand.Execute(target);
            e.Handled = true;
            return;
        }
    }
}

// Renders host visualizer colors (ASCII strings, code and data, heat map) with procedure annotations.
public sealed class VisualizerControl : Control
{
    public static readonly StyledProperty<Visualization?> VisualizationProperty =
        AvaloniaProperty.Register<VisualizerControl, Visualization?>(nameof(Visualization));
    public static readonly StyledProperty<int> LineLengthProperty =
        AvaloniaProperty.Register<VisualizerControl, int>(nameof(LineLength), 64);
    public static readonly StyledProperty<int> ZoomProperty =
        AvaloniaProperty.Register<VisualizerControl, int>(nameof(Zoom), 2);
    public static readonly StyledProperty<ICommand?> NavigateCommandProperty =
        AvaloniaProperty.Register<VisualizerControl, ICommand?>(nameof(NavigateCommand));
    public Visualization? Visualization { get => GetValue(VisualizationProperty); set => SetValue(VisualizationProperty, value); }
    public int LineLength { get => GetValue(LineLengthProperty); set => SetValue(LineLengthProperty, value); }
    public int Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    public ICommand? NavigateCommand { get => GetValue(NavigateCommandProperty); set => SetValue(NavigateCommandProperty, value); }
    private WriteableBitmap? bitmap;

    static VisualizerControl() => AffectsMeasure<VisualizerControl>(VisualizationProperty, LineLengthProperty, ZoomProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == VisualizationProperty || change.Property == LineLengthProperty)
        {
            bitmap?.Dispose();
            bitmap = null;
            InvalidateVisual();
        }
    }

    private int Lines => Visualization is { } v ? (v.Colors.Length + LineLength - 1) / LineLength : 0;
    protected override Size MeasureOverride(Size availableSize) => new(LineLength * Zoom + 160, Math.Max(20, Lines * Zoom));

    private WriteableBitmap? CreateBitmap()
    {
        if (Visualization is not { Colors.Length: > 0 } visualization) return null;
        var image = new WriteableBitmap(new PixelSize(LineLength, Lines), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var buffer = image.Lock();
        var row = new int[LineLength];
        for (var y = 0; y < Lines; ++y)
        {
            Array.Clear(row);
            var count = Math.Min(LineLength, visualization.Colors.Length - y * LineLength);
            Array.Copy(visualization.Colors, y * LineLength, row, 0, count);
            System.Runtime.InteropServices.Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, LineLength);
        }
        return image;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        bitmap ??= CreateBitmap();
        if (bitmap is null || Visualization is not { } visualization) return;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            context.DrawImage(bitmap, new Rect(0, 0, LineLength * Zoom, Lines * Zoom));
        foreach (var annotation in visualization.Annotations)
        {
            var y = annotation.Offset / LineLength * Zoom;
            context.DrawLine(new Pen(Brushes.Orange), new Point(annotation.Offset % LineLength * Zoom, y), new Point(LineLength * Zoom + 6, y));
            context.DrawText(MemoryBrushes.Text(annotation.Text, Brushes.Orange, 10), new Point(LineLength * Zoom + 8, y - 6));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Visualization is not { } visualization) return;
        var point = e.GetPosition(this);
        if (point.X >= LineLength * Zoom) return;
        var offset = (long) (point.Y / Zoom) * LineLength + (long) (point.X / Zoom);
        if (offset >= visualization.Colors.Length) return;
        var target = new MemoryTarget(visualization.Address, offset);
        if (NavigateCommand?.CanExecute(target) == true) NavigateCommand.Execute(target);
        e.Handled = true;
    }
}
