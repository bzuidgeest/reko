using System.Globalization;
using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// Colors for the span styles the host emits, matching the Windows Forms default UI preferences.
internal static class CodeBrushes
{
    private static readonly Dictionary<string, (IBrush Dark, IBrush Light)> styles = new()
    {
        ["keyword"] = (Brush("#569CD6"), Brush("#0000FF")),
        ["type"] = (Brush("#4EC9B0"), Brush("#2B91AF")),
        ["comment"] = (Brush("#6A9955"), Brush("#008000")),
        ["label"] = (Brush("#DCA060"), Brush("#A31515")),
        ["link"] = (Brush("#3BA7FF"), Brush("#0066CC")),
        ["mnemonic"] = (Brush("#C586C0"), Brush("#800080")),
        ["address"] = (Brush("#9AA5B1"), Brush("#5A6570")),
        ["bytes"] = (Brush("#7F8C98"), Brush("#7A7A7A")),
        ["data"] = (Brush("#B5CEA8"), Brush("#09885A")),
        ["string"] = (Brush("#CE9178"), Brush("#A31515")),
        ["number"] = (Brush("#B5CEA8"), Brush("#09885A")),
    };
    public static readonly IBrush Selection = new SolidColorBrush(Color.FromArgb(0x60, 0x3A, 0x7B, 0xD5));
    public static readonly IBrush Mirrored = new SolidColorBrush(Color.FromArgb(0x40, 0xE8, 0xC0, 0x30));
    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
    public static IBrush For(string? style, bool light) =>
        style is not null && styles.TryGetValue(style, out var brush) ? light ? brush.Light : brush.Dark
            : light ? Brushes.Black : Brushes.Gainsboro;
    public static FormattedText Text(string value, IBrush brush, double size = 13, bool underline = false, Typeface? face = null)
    {
        var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face ?? new Typeface("monospace"), size, brush);
        if (underline) text.SetTextDecorations(TextDecorations.Underline);
        return text;
    }
}

// Lines of a host-side virtual document, fetched in pages when first displayed. Unloaded lines read as empty.
public sealed class VirtualCodeLines(int count, Func<int, int, Task<CodeText>> fetch) : IReadOnlyList<CodeLine>
{
    public const int PageSize = 200;
    private static readonly CodeLine Placeholder = new([]);
    private readonly Dictionary<int, IReadOnlyList<CodeLine>> pages = [];
    private readonly Dictionary<int, Task> pending = [];
    public int Count { get; } = count;
    public int MaxColumns { get; private set; }
    // Raised on the UI thread when a page arrives.
    public event Action? PageLoaded;
    public bool IsLoaded(int index) => pages.ContainsKey(index / PageSize);
    public CodeLine this[int index]
    {
        get
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (pages.TryGetValue(index / PageSize, out var page))
                return index % PageSize < page.Count ? page[index % PageSize] : Placeholder;
            _ = LoadAsync(index / PageSize);
            return Placeholder;
        }
    }
    public async Task EnsureAsync(int first, int last)
    {
        first = Math.Max(0, first);
        last = Math.Min(Count - 1, last);
        for (var page = first / PageSize; page <= last / PageSize && last >= 0; ++page)
            await LoadAsync(page);
    }
    private Task LoadAsync(int page)
    {
        if (pages.ContainsKey(page)) return Task.CompletedTask;
        if (pending.TryGetValue(page, out var running)) return running;
        var task = Fetch(page);
        pending[page] = task;
        return task;
    }
    private async Task Fetch(int page)
    {
        try
        {
            var text = await fetch(page * PageSize, Math.Min(PageSize, Count - page * PageSize));
            pages[page] = text.Lines;
            MaxColumns = Math.Max(MaxColumns, text.Lines.Count == 0 ? 0 : text.Lines.Max(line => line.Spans.Sum(span => span.Text.Length)));
            PageLoaded?.Invoke();
        }
        // A stale revision is replaced by the document reload that follows every host change.
        catch (Exception exception) when (exception is Reko.Modern.Client.HostException or OperationCanceledException) { }
        finally { pending.Remove(page); }
    }
    public IEnumerator<CodeLine> GetEnumerator()
    {
        for (var i = 0; i < Count; ++i) yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

// The Windows Forms TextView: styled lines with hyperlinks, a selected line range and keyboard navigation.
// Only the lines inside the enclosing scroll viewport are drawn, so large procedures stay responsive.
public sealed class CodeViewControl : StyledView
{
    public static readonly StyledProperty<IReadOnlyList<CodeLine>?> LinesProperty =
        AvaloniaProperty.Register<CodeViewControl, IReadOnlyList<CodeLine>?>(nameof(Lines));
    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<CodeViewControl, int>(nameof(SelectedIndex), -1, defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<int> SelectionAnchorProperty =
        AvaloniaProperty.Register<CodeViewControl, int>(nameof(SelectionAnchor), -1, defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<string?> MirroredAddressProperty =
        AvaloniaProperty.Register<CodeViewControl, string?>(nameof(MirroredAddress));
    public static readonly StyledProperty<ICommand?> NavigateCommandProperty =
        AvaloniaProperty.Register<CodeViewControl, ICommand?>(nameof(NavigateCommand));
    public static readonly StyledProperty<ICommand?> ActivateCommandProperty =
        AvaloniaProperty.Register<CodeViewControl, ICommand?>(nameof(ActivateCommand));
    public static readonly StyledProperty<int> TopLineProperty =
        AvaloniaProperty.Register<CodeViewControl, int>(nameof(TopLine), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    // The first visible line; set by scrolling and, when set from outside, scrolls the view like Forms' TopAddress.
    public int TopLine { get => GetValue(TopLineProperty); set => SetValue(TopLineProperty, value); }
    public IReadOnlyList<CodeLine>? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
    public int SelectedIndex { get => GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }
    public int SelectionAnchor { get => GetValue(SelectionAnchorProperty); set => SetValue(SelectionAnchorProperty, value); }
    // Lines at this address are highlighted, as Forms mirrors the selection between the listing and the code.
    public string? MirroredAddress { get => GetValue(MirroredAddressProperty); set => SetValue(MirroredAddressProperty, value); }
    // Executed with the clicked CodeSpan when a navigable span is clicked or Enter is pressed on it.
    public ICommand? NavigateCommand { get => GetValue(NavigateCommandProperty); set => SetValue(NavigateCommandProperty, value); }
    // Executed when the control gains focus, so the document knows which pane commands apply to.
    public ICommand? ActivateCommand { get => GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }

    private ScrollViewer? scroller;
    private int maxColumns;
    private bool scrolling;

    static CodeViewControl()
    {
        AffectsMeasure<CodeViewControl>(LinesProperty);
        AffectsRender<CodeViewControl>(LinesProperty, SelectedIndexProperty, SelectionAnchorProperty, MirroredAddressProperty);
        FocusableProperty.OverrideDefaultValue<CodeViewControl>(true);
    }

    public static string TextOf(CodeLine line) => string.Concat(line.Spans.Select(span => span.Text));
    public string SelectedText => Lines is { } lines && SelectedIndex >= 0
        ? string.Join(Environment.NewLine, Enumerable.Range(Low, High - Low + 1).Where(i => i < lines.Count).Select(i => TextOf(lines[i])))
        : "";
    private int Low => SelectionAnchor < 0 ? SelectedIndex : Math.Min(SelectionAnchor, SelectedIndex);
    private int High => SelectionAnchor < 0 ? SelectedIndex : Math.Max(SelectionAnchor, SelectedIndex);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LinesProperty)
        {
            if (change.OldValue is VirtualCodeLines old) old.PageLoaded -= PageLoaded;
            if (Lines is VirtualCodeLines lines)
            {
                if (scroller is not null) lines.PageLoaded += PageLoaded;
                maxColumns = Math.Max(120, lines.MaxColumns);
            }
            else
                maxColumns = Lines?.Count > 0 ? Lines.Max(line => line.Spans.Sum(span => span.Text.Length)) : 0;
            if (TopLine > 0) Dispatcher.UIThread.Post(ScrollToTop, DispatcherPriority.Loaded);
        }
        else if (change.Property == TopLineProperty && !scrolling)
            Dispatcher.UIThread.Post(ScrollToTop, DispatcherPriority.Loaded);
        // Runs after any pending TopLine positioning, so a line selected at a new top does not scroll it away.
        else if (change.Property == SelectedIndexProperty && SelectedIndex >= 0)
            Dispatcher.UIThread.Post(() => { if (SelectedIndex >= 0) ScrollTo(scroller, SelectedIndex * LineHeight, LineHeight); },
                DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        scroller = this.FindAncestorOfType<ScrollViewer>();
        if (scroller is not null) scroller.ScrollChanged += ScrollChanged;
        if (Lines is VirtualCodeLines lines) lines.PageLoaded += PageLoaded;
        if (TopLine > 0) Dispatcher.UIThread.Post(ScrollToTop, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (scroller is not null) scroller.ScrollChanged -= ScrollChanged;
        if (Lines is VirtualCodeLines lines) lines.PageLoaded -= PageLoaded;
        scroller = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        InvalidateVisual();
        if (scroller is null) return;
        var top = (int) Math.Round(scroller.Offset.Y / LineHeight);
        if (top == TopLine) return;
        scrolling = true;
        try { SetCurrentValue(TopLineProperty, top); }
        finally { scrolling = false; }
    }

    private void ScrollToTop()
    {
        if (scroller is null) return;
        var y = TopLine * LineHeight;
        if (Math.Abs(scroller.Offset.Y - y) >= 1) scroller.Offset = new Vector(scroller.Offset.X, y);
    }

    private void PageLoaded()
    {
        if (Lines is VirtualCodeLines lines && lines.MaxColumns > maxColumns)
        {
            maxColumns = lines.MaxColumns;
            InvalidateMeasure();
        }
        InvalidateVisual();
    }

    // Scrolls vertically just enough to show the band [top, top + height).
    internal static void ScrollTo(ScrollViewer? scroller, double top, double height, double left = double.NaN, double width = 0)
    {
        if (scroller is null) return;
        var offset = scroller.Offset;
        var viewport = scroller.Viewport;
        var y = top < offset.Y ? top : top + height > offset.Y + viewport.Height ? top + height - viewport.Height : offset.Y;
        var x = double.IsNaN(left) ? offset.X
            : left < offset.X ? left : left + width > offset.X + viewport.Width ? left + width - viewport.Width : offset.X;
        if (x != offset.X || y != offset.Y) scroller.Offset = new Vector(Math.Max(0, x), Math.Max(0, y));
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(200, (maxColumns + 2) * charWidth), Math.Max(LineHeight, (Lines?.Count ?? 0) * LineHeight));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(ColorFor("Code background", Brushes.Transparent), new Rect(Bounds.Size));
        if (Lines is not { Count: > 0 } lines) return;
        var light = ActualThemeVariant == ThemeVariant.Light;
        var top = scroller?.Offset.Y ?? 0;
        var height = scroller?.Viewport.Height is > 0 and var viewport ? viewport : Bounds.Height;
        var first = Math.Max(0, (int) (top / LineHeight) - 1);
        var last = Math.Min(lines.Count - 1, (int) ((top + height) / LineHeight) + 1);
        for (var index = first; index <= last; ++index)
        {
            var line = lines[index];
            var y = index * LineHeight;
            if (SelectedIndex >= 0 && index >= Low && index <= High)
                context.FillRectangle(CodeBrushes.Selection, new Rect(0, y, Bounds.Width, LineHeight));
            else if (MirroredAddress is { } mirrored && line.Address == mirrored)
                context.FillRectangle(CodeBrushes.Mirrored, new Rect(0, y, Bounds.Width, LineHeight));
            var x = 0.0;
            foreach (var span in line.Spans)
            {
                if (span.Text.Length == 0) continue;
                var key = span.Style switch { "keyword" => "Keyword", "comment" => "Comment", "mnemonic" => "Opcode", _ => null };
                var brush = CodeBrushes.For(span.Style, light);
                if (key is not null)
                {
                    if (index < Low || index > High)
                        context.FillRectangle(ColorFor(key + " background", Brushes.Transparent),
                            new Rect(x, y, span.Text.Length * charWidth, LineHeight));
                    brush = ColorFor(key, brush);
                }
                else if (span.Style is null or "" or "text") brush = ColorFor("Code", brush);
                context.DrawText(CodeBrushes.Text(span.Text, brush, PointSize, span.TargetKind is "address" or "procedure", Face),
                    new Point(x, y));
                x += span.Text.Length * charWidth;
            }
        }
    }

    private (int Line, CodeSpan? Span) HitTest(Point point)
    {
        if (Lines is not { Count: > 0 } lines) return (-1, null);
        var index = Math.Clamp((int) (point.Y / LineHeight), 0, lines.Count - 1);
        var column = (int) (point.X / charWidth);
        foreach (var span in lines[index].Spans)
        {
            if (column < span.Text.Length) return (index, span);
            column -= span.Text.Length;
        }
        return (index, null);
    }

    private static bool Navigable(CodeSpan? span) => span?.TargetKind is "address" or "procedure" && span.Target is not null;

    private void Navigate(CodeSpan span)
    {
        if (NavigateCommand?.CanExecute(span) == true) NavigateCommand.Execute(span);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (ActivateCommand?.CanExecute(null) == true) ActivateCommand.Execute(null);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsRightButtonPressed) return;
        Focus();
        var (line, span) = HitTest(e.GetPosition(this));
        if (line < 0) return;
        if (point.Properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (SelectionAnchor < 0) SetCurrentValue(SelectionAnchorProperty, Math.Max(0, SelectedIndex));
        }
        else if (!point.Properties.IsRightButtonPressed || line < Low || line > High)
            SetCurrentValue(SelectionAnchorProperty, -1);
        SetCurrentValue(SelectedIndexProperty, line);
        if (point.Properties.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Navigable(span))
            Navigate(span!);
        e.Handled = point.Properties.IsLeftButtonPressed;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Lines is not { Count: > 0 } lines) return;
        var page = Math.Max(1, (int) ((scroller?.Viewport.Height ?? Bounds.Height) / LineHeight) - 1);
        var target = e.Key switch
        {
            Key.Up => SelectedIndex - 1,
            Key.Down => SelectedIndex + 1,
            Key.PageUp => SelectedIndex - page,
            Key.PageDown => SelectedIndex + page,
            Key.Home when e.KeyModifiers.HasFlag(KeyModifiers.Control) => 0,
            Key.End when e.KeyModifiers.HasFlag(KeyModifiers.Control) => lines.Count - 1,
            _ => int.MinValue
        };
        if (target != int.MinValue)
        {
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (shift && SelectionAnchor < 0) SetCurrentValue(SelectionAnchorProperty, Math.Max(0, SelectedIndex));
            if (!shift) SetCurrentValue(SelectionAnchorProperty, -1);
            SetCurrentValue(SelectedIndexProperty, Math.Clamp(target, 0, lines.Count - 1));
            e.Handled = true;
        }
        else if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && SelectedIndex >= 0
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            _ = global::Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, SelectedText);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SelectedIndex >= 0 && SelectedIndex < lines.Count
            && lines[SelectedIndex].Spans.FirstOrDefault(Navigable) is { } link)
        {
            Navigate(link);
            e.Handled = true;
        }
    }
}

// The Windows Forms control-flow graph viewer: layered top-down layout of blocks with their code, zoomable with
// Ctrl+wheel, +, - and Ctrl+0 as in Forms, and keyboard navigable.
public sealed class FlowGraphControl : Control
{
    public static readonly StyledProperty<FlowGraph?> GraphProperty =
        AvaloniaProperty.Register<FlowGraphControl, FlowGraph?>(nameof(Graph));
    public static readonly StyledProperty<FlowGraphNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<FlowGraphControl, FlowGraphNode?>(nameof(SelectedNode), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<FlowGraphControl, double>(nameof(Zoom), 1.0, defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<ICommand?> OpenCommandProperty =
        AvaloniaProperty.Register<FlowGraphControl, ICommand?>(nameof(OpenCommand));
    public FlowGraph? Graph { get => GetValue(GraphProperty); set => SetValue(GraphProperty, value); }
    public FlowGraphNode? SelectedNode { get => GetValue(SelectedNodeProperty); set => SetValue(SelectedNodeProperty, value); }
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    // Executed with the selected node on double-click or Enter.
    public ICommand? OpenCommand { get => GetValue(OpenCommandProperty); set => SetValue(OpenCommandProperty, value); }

    private const double LineHeight = 16, Padding = 6, LayerGap = 50, NodeGap = 30;
    private readonly double charWidth = CodeBrushes.Text("0", Brushes.White, 12).Width;
    private Dictionary<string, Rect> layout = [];
    private Size extent;

    public FlowGraphControl() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    static FlowGraphControl()
    {
        AffectsMeasure<FlowGraphControl>(GraphProperty, ZoomProperty);
        AffectsRender<FlowGraphControl>(GraphProperty, SelectedNodeProperty, ZoomProperty);
        FocusableProperty.OverrideDefaultValue<FlowGraphControl>(true);
    }

    public IReadOnlyDictionary<string, Rect> NodeBounds => layout;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GraphProperty) Layout();
    }

    // Layers follow the longest forward path from the first block; edges back to earlier layers are drawn as loops.
    private void Layout()
    {
        layout = [];
        extent = default;
        if (Graph is not { Nodes.Count: > 0 } graph) return;
        var index = graph.Nodes.Select((node, i) => (node.Id, i)).ToDictionary(item => item.Id, item => item.i);
        var successors = graph.Edges.Where(edge => index.ContainsKey(edge.From) && index.ContainsKey(edge.To))
            .GroupBy(edge => edge.From).ToDictionary(group => group.Key, group => group.Select(edge => edge.To).ToArray());
        var layer = new Dictionary<string, int>();
        var state = new Dictionary<string, int>();
        var order = new List<string>();
        void Visit(string id)
        {
            var stack = new Stack<(string Id, int Next)>();
            stack.Push((id, 0));
            state[id] = 1;
            while (stack.Count > 0)
            {
                var (current, next) = stack.Pop();
                var succ = successors.GetValueOrDefault(current, []);
                if (next < succ.Length)
                {
                    stack.Push((current, next + 1));
                    if (!state.ContainsKey(succ[next])) { state[succ[next]] = 1; stack.Push((succ[next], 0)); }
                }
                else { state[current] = 2; order.Add(current); }
            }
        }
        foreach (var node in graph.Nodes) if (!state.ContainsKey(node.Id)) Visit(node.Id);
        order.Reverse();
        var position = order.Select((id, i) => (id, i)).ToDictionary(item => item.id, item => item.i);
        foreach (var id in order)
        {
            layer.TryAdd(id, 0);
            foreach (var succ in successors.GetValueOrDefault(id, []))
                if (position[succ] > position[id]) layer[succ] = Math.Max(layer.GetValueOrDefault(succ), layer[id] + 1);
        }
        var y = Padding;
        var width = 0.0;
        foreach (var group in graph.Nodes.GroupBy(node => layer[node.Id]).OrderBy(group => group.Key))
        {
            var x = Padding;
            var height = 0.0;
            foreach (var node in group)
            {
                var size = NodeSize(node);
                layout[node.Id] = new Rect(x, y, size.Width, size.Height);
                x += size.Width + NodeGap;
                height = Math.Max(height, size.Height);
            }
            width = Math.Max(width, x);
            y += height + LayerGap;
        }
        extent = new Size(width + 40, y);
    }

    private Size NodeSize(FlowGraphNode node)
    {
        var columns = Math.Max(node.Name.Length + 1, node.Lines.Count == 0 ? 0 : node.Lines.Max(line => CodeViewControl.TextOf(line).Length));
        return new Size(Math.Min(80, columns) * charWidth + 2 * Padding, (node.Lines.Count + 1) * LineHeight + 2 * Padding);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(200, extent.Width * Zoom), Math.Max(120, extent.Height * Zoom));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var light = ActualThemeVariant == ThemeVariant.Light;
        context.FillRectangle(light ? Brushes.White : new SolidColorBrush(Color.Parse("#19212B")), new Rect(Bounds.Size));
        if (Graph is not { } graph) return;
        using var _ = context.PushTransform(Matrix.CreateScale(Zoom, Zoom));
        var edgePen = new Pen(Brushes.SlateGray, 1);
        foreach (var edge in graph.Edges)
        {
            if (!layout.TryGetValue(edge.From, out var from) || !layout.TryGetValue(edge.To, out var to)) continue;
            Point start, end;
            if (to.Top > from.Top)
            {
                start = new Point(from.Center.X, from.Bottom);
                end = new Point(to.Center.X, to.Top);
                var middle = (start.Y + end.Y) / 2;
                context.DrawLine(edgePen, start, new Point(start.X, middle));
                context.DrawLine(edgePen, new Point(start.X, middle), new Point(end.X, middle));
                context.DrawLine(edgePen, new Point(end.X, middle), end);
                context.DrawLine(edgePen, end, end + new Vector(-4, -7));
                context.DrawLine(edgePen, end, end + new Vector(4, -7));
            }
            else
            {
                // Loop back to an earlier block along the right side.
                var right = Math.Max(from.Right, to.Right) + 12;
                start = new Point(from.Right, from.Center.Y);
                end = new Point(to.Right, to.Top + LineHeight);
                context.DrawLine(edgePen, start, new Point(right, start.Y));
                context.DrawLine(edgePen, new Point(right, start.Y), new Point(right, end.Y));
                context.DrawLine(edgePen, new Point(right, end.Y), end);
                context.DrawLine(edgePen, end, end + new Vector(7, -4));
                context.DrawLine(edgePen, end, end + new Vector(7, 4));
            }
        }
        foreach (var node in graph.Nodes)
        {
            if (!layout.TryGetValue(node.Id, out var bounds)) continue;
            var selected = SelectedNode?.Id == node.Id;
            context.DrawRectangle(new SolidColorBrush(light ? Color.Parse(selected ? "#D6E8FF" : "#FFE0E0") : Color.Parse(selected ? "#254D72" : "#263646")),
                new Pen(selected ? Brushes.DeepSkyBlue : Brushes.SlateGray, selected ? 2 : 1), bounds, 3, 3);
            using var clip = context.PushClip(bounds);
            context.DrawText(CodeBrushes.Text(node.Name + ":", CodeBrushes.For("label", light), 12), bounds.TopLeft + new Vector(Padding, Padding));
            for (var i = 0; i < node.Lines.Count; ++i)
            {
                var x = bounds.X + Padding;
                foreach (var span in node.Lines[i].Spans)
                {
                    if (span.Text.Length == 0) continue;
                    context.DrawText(CodeBrushes.Text(span.Text, CodeBrushes.For(span.Style, light), 12), new Point(x, bounds.Y + Padding + (i + 1) * LineHeight));
                    x += span.Text.Length * charWidth;
                }
            }
        }
    }

    private void Open()
    {
        if (SelectedNode is { } node && OpenCommand?.CanExecute(node) == true) OpenCommand.Execute(node);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var position = e.GetPosition(this) / Zoom;
        var hit = Graph?.Nodes.FirstOrDefault(node => layout.TryGetValue(node.Id, out var bounds) && bounds.Contains(position));
        if (hit is null) return;
        SetCurrentValue(SelectedNodeProperty, hit);
        if (e.ClickCount == 2) Open();
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        SetCurrentValue(ZoomProperty, Math.Clamp(Zoom * (e.Delta.Y > 0 ? 1.2 : 1 / 1.2), 0.1, 5));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Add or Key.OemPlus) SetCurrentValue(ZoomProperty, Math.Min(5, Zoom * 1.2));
        else if (e.Key is Key.Subtract or Key.OemMinus) SetCurrentValue(ZoomProperty, Math.Max(0.1, Zoom / 1.2));
        else if (e.Key == Key.D0 && e.KeyModifiers.HasFlag(KeyModifiers.Control)) SetCurrentValue(ZoomProperty, 1.0);
        else if (e.Key == Key.Enter) Open();
        else if (Graph is { Nodes.Count: > 0 } graph && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            var nodes = graph.Nodes;
            var index = Math.Max(0, nodes.ToList().FindIndex(node => node.Id == SelectedNode?.Id));
            FlowGraphNode? next = null;
            if (e.Key == Key.Left) next = nodes[Math.Max(0, index - 1)];
            else if (e.Key == Key.Right) next = nodes[Math.Min(nodes.Count - 1, index + 1)];
            else
            {
                // Up and Down follow control flow: to a predecessor or to the first successor.
                var id = nodes[index].Id;
                var neighbour = e.Key == Key.Down
                    ? graph.Edges.FirstOrDefault(edge => edge.From == id)?.To
                    : graph.Edges.FirstOrDefault(edge => edge.To == id)?.From;
                next = nodes.FirstOrDefault(node => node.Id == neighbour) ?? nodes[index];
            }
            SetCurrentValue(SelectedNodeProperty, next);
            if (layout.TryGetValue(next.Id, out var bounds))
                CodeViewControl.ScrollTo(this.FindAncestorOfType<ScrollViewer>(), bounds.Y * Zoom, bounds.Height * Zoom, bounds.X * Zoom, bounds.Width * Zoom);
        }
        else return;
        e.Handled = true;
    }
}

// Lightweight C coloring for decompiled output files, which the host serves as plain text.
public static class CSyntax
{
    private static readonly HashSet<string> keywords =
    [
        "auto", "break", "case", "const", "continue", "default", "do", "else", "enum", "extern", "for", "goto", "if",
        "inline", "register", "return", "sizeof", "static", "struct", "switch", "typedef", "union", "volatile", "while",
        "__cdecl", "__stdcall", "__fastcall", "__thiscall", "__pascal", "#include", "#define", "#pragma", "#ifdef", "#ifndef", "#endif"
    ];
    private static readonly HashSet<string> types =
    [
        "void", "char", "short", "int", "long", "float", "double", "signed", "unsigned", "bool", "byte", "word16", "word32",
        "word64", "word128", "int8", "int16", "int32", "int64", "uint8", "uint16", "uint32", "uint64", "real32", "real64",
        "real80", "ptr32", "ptr64", "segptr32", "cu8", "cui16", "cui32", "wchar_t", "size_t"
    ];

    public static IReadOnlyList<CodeLine> Colorize(string text)
    {
        var lines = new List<CodeLine>();
        var inComment = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var spans = new List<CodeSpan>();
            var plain = new StringBuilder();
            void Flush() { if (plain.Length > 0) { spans.Add(new(plain.ToString())); plain.Clear(); } }
            var i = 0;
            while (i < line.Length)
            {
                if (inComment)
                {
                    var end = line.IndexOf("*/", i, StringComparison.Ordinal);
                    var stop = end < 0 ? line.Length : end + 2;
                    spans.Add(new(line[i..stop], "comment"));
                    inComment = end < 0;
                    i = stop;
                    continue;
                }
                var c = line[i];
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') { Flush(); spans.Add(new(line[i..], "comment")); break; }
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '*') { Flush(); inComment = true; spans.Add(new("/*", "comment")); i += 2; continue; }
                if (c is '"' or '\'')
                {
                    Flush();
                    var j = i + 1;
                    while (j < line.Length && line[j] != c) j += line[j] == '\\' ? 2 : 1;
                    j = Math.Min(line.Length, j + 1);
                    spans.Add(new(line[i..j], "string"));
                    i = j;
                    continue;
                }
                if (char.IsLetter(c) || c is '_' or '#')
                {
                    var j = i + 1;
                    while (j < line.Length && (char.IsLetterOrDigit(line[j]) || line[j] == '_')) ++j;
                    var word = line[i..j];
                    var style = keywords.Contains(word) ? "keyword" : types.Contains(word) || word.StartsWith("Eq_", StringComparison.Ordinal) ? "type" : null;
                    if (style is null) plain.Append(word); else { Flush(); spans.Add(new(word, style)); }
                    i = j;
                    continue;
                }
                if (char.IsDigit(c))
                {
                    Flush();
                    var j = i + 1;
                    while (j < line.Length && (char.IsLetterOrDigit(line[j]) || line[j] == '.')) ++j;
                    spans.Add(new(line[i..j], "number"));
                    i = j;
                    continue;
                }
                plain.Append(c);
                ++i;
            }
            Flush();
            lines.Add(new(spans));
        }
        return lines;
    }

    public static IReadOnlyList<CodeLine> Plain(string text) =>
        text.Split('\n').Select(line => new CodeLine([new CodeSpan(line.TrimEnd('\r'))])).ToArray();
}
