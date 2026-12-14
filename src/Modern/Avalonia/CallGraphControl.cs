using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed class CallGraphControl : Control
{
    private bool attached;
    public static readonly StyledProperty<IEnumerable<CallGraphNode>> NodesProperty =
        AvaloniaProperty.Register<CallGraphControl, IEnumerable<CallGraphNode>>(nameof(Nodes), []);
    public static readonly StyledProperty<IEnumerable<CallGraphEdge>> EdgesProperty =
        AvaloniaProperty.Register<CallGraphControl, IEnumerable<CallGraphEdge>>(nameof(Edges), []);
    public static readonly StyledProperty<CallGraphNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<CallGraphControl, CallGraphNode?>(nameof(SelectedNode), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<ICommand?> OpenCommandProperty =
        AvaloniaProperty.Register<CallGraphControl, ICommand?>(nameof(OpenCommand));
    public IEnumerable<CallGraphNode> Nodes { get => GetValue(NodesProperty); set => SetValue(NodesProperty, value); }
    public IEnumerable<CallGraphEdge> Edges { get => GetValue(EdgesProperty); set => SetValue(EdgesProperty, value); }
    public CallGraphNode? SelectedNode { get => GetValue(SelectedNodeProperty); set => SetValue(SelectedNodeProperty, value); }
    public ICommand? OpenCommand { get => GetValue(OpenCommandProperty); set => SetValue(OpenCommandProperty, value); }

    private readonly ICallGraphLayout layoutEngine;

    public CallGraphControl() : this(new GraphvizCallGraphLayout()) { }

    internal CallGraphControl(ICallGraphLayout layoutEngine)
    {
        this.layoutEngine = layoutEngine;
        Focusable = true;
    }
    static CallGraphControl() => AffectsRender<CallGraphControl>(NodesProperty, EdgesProperty, SelectedNodeProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedNodeProperty) RevealSelection();
        if (change.Property == ZoomProperty) ZoomChanged(change.GetOldValue<double>());
        if (change.Property == NodesProperty || change.Property == EdgesProperty)
        {
            if (attached)
            {
                if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= CollectionChanged;
                if (change.NewValue is INotifyCollectionChanged current) current.CollectionChanged += CollectionChanged;
            }
            ScheduleLayout();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        scroller = this.FindAncestorOfType<ScrollViewer>();
        if (scroller is not null) scroller.ScrollChanged += Scrolled;
        ScheduleLayout();
        if (Nodes is INotifyCollectionChanged nodes) nodes.CollectionChanged += CollectionChanged;
        if (Edges is INotifyCollectionChanged edges) edges.CollectionChanged += CollectionChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Nodes is INotifyCollectionChanged nodes) nodes.CollectionChanged -= CollectionChanged;
        if (Edges is INotifyCollectionChanged edges) edges.CollectionChanged -= CollectionChanged;
        attached = false;
        pending?.Cancel();
        if (scroller is not null) scroller.ScrollChanged -= Scrolled;
        scroller = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ScheduleLayout();
        InvalidateVisual();
    }

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<CallGraphControl, double>(nameof(Zoom), 1, coerce: (_, value) => Math.Clamp(value, 0.1, 3));
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    private ScrollViewer? scroller;
    private CancellationTokenSource? pending;
    private bool scheduled;
    private string? message;
    internal CallGraphLayout Layout { get; private set; } = new();
    private readonly Dictionary<CallGraphLayout.Route, StreamGeometry> paths = [];

    // A single page raises a collection change for each procedure and each edge.
    private void ScheduleLayout()
    {
        if (!attached || scheduled) return;
        pending?.Cancel();
        scheduled = true;
        Dispatcher.UIThread.Post(Rebuild);
    }

    private async void Rebuild()
    {
        scheduled = false;
        if (!attached) return;
        using var request = new CancellationTokenSource();
        pending = request;
        var nodes = Nodes.ToArray();
        var edges = Edges.ToArray();
        message = nodes.Length == 0 ? null : "Laying out calls…";
        InvalidateVisual();
        try
        {
            var next = nodes.Length == 0 ? new CallGraphLayout()
                : await Task.Run(() => layoutEngine.CreateAsync(nodes, edges, request.Token), request.Token);
            if (request.IsCancellationRequested) return;
            Layout = next;
            paths.Clear();
            message = null;
            InvalidateMeasure();
            InvalidateVisual();
            Dispatcher.UIThread.Post(() =>
            {
                if (Layout != next || scroller is null) return;
                if (SelectedNode is not null) RevealSelection();
                else if (next.Boxes.Count > 0)
                {
                    var first = next.Boxes.Values.MinBy(b => b.Bounds.Top)!;
                    scroller.Offset = new(Math.Max(0, first.Bounds.Center.X * Zoom - scroller.Viewport.Width / 2), 0);
                }
            }, DispatcherPriority.Loaded);
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Layout = new();
            paths.Clear();
            message = $"Cannot lay out calls: {ex.Message}";
            InvalidateMeasure();
            InvalidateVisual();
        }
        finally
        {
            if (pending == request) pending = null;
        }
    }

    private void Scrolled(object? sender, ScrollChangedEventArgs e) => InvalidateVisual();

    private void RevealSelection()
    {
        if (SelectedNode is null || !Layout.Boxes.TryGetValue(SelectedNode.ProcedureId, out var box)) return;
        var rect = box.Bounds.Inflate(14);
        CodeViewControl.ScrollTo(scroller, rect.Top * Zoom, rect.Height * Zoom, rect.Left * Zoom, rect.Width * Zoom);
    }

    private Point? zoomAnchor;
    private void ZoomChanged(double previous)
    {
        InvalidateMeasure();
        InvalidateVisual();
        if (scroller is not { } viewer) return;
        var anchor = zoomAnchor ?? new Point(viewer.Viewport.Width / 2, viewer.Viewport.Height / 2);
        var offset = (viewer.Offset + (Vector) anchor) * (Zoom / previous) - (Vector) anchor;
        Dispatcher.UIThread.Post(() => viewer.Offset = offset, DispatcherPriority.Loaded);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(240, Layout.Extent.Width * Zoom), Math.Max(120, Layout.Extent.Height * Zoom));

    private static readonly IBrush BackgroundBrush = Brush.Parse("#19212B");
    private static readonly IBrush NodeBrush = Brush.Parse("#263646");
    private static readonly IBrush SelectedBrush = Brush.Parse("#254D72");
    private static readonly Pen Border = new(Brushes.SlateGray);
    private static readonly Pen Normal = new(Brush.Parse("#91A7BC"), 1.4);
    private static readonly Pen Muted = new(Brush.Parse("#445566"));
    private static readonly Pen Incoming = new(Brush.Parse("#FFBD69"), 2.2);
    private static readonly Pen Outgoing = new(Brush.Parse("#51D5E7"), 2.2);
    private static readonly Pen Selection = new(Brushes.DeepSkyBlue, 2);

    private StreamGeometry PathFor(CallGraphLayout.Route route)
    {
        if (paths.TryGetValue(route, out var geometry)) return geometry;
        geometry = new StreamGeometry();
        using var path = geometry.Open();
        path.BeginFigure(route.Start, false);
        foreach (var segment in route.Segments)
        {
            if (segment.Control1 is { } a && segment.Control2 is { } b)
                path.CubicBezierTo(a, b, segment.End);
            else path.LineTo(segment.End);
        }
        path.EndFigure(false);
        var end = route.Segments[^1].End;
        var direction = route.Tip - end;
        var side = new Vector(-direction.Y, direction.X) * 0.42;
        path.BeginFigure(route.Tip, true);
        path.LineTo(end + side);
        path.LineTo(end - side);
        path.EndFigure(true);
        return paths[route] = geometry;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(BackgroundBrush, new Rect(Bounds.Size));
        var viewport = scroller is null ? new Rect(Bounds.Size) : new Rect((Point) scroller.Offset, scroller.Viewport);
        if (message is not null)
        {
            DrawText(context, message, viewport.Position + new Vector(12, 12), Brushes.LightSteelBlue);
            return;
        }
        using var scale = context.PushTransform(Matrix.CreateScale(Zoom, Zoom));
        var visible = new Rect(viewport.Position / Zoom, viewport.Size / Zoom).Inflate(4);
        var selection = SelectedNode?.ProcedureId;
        var neighbors = new Dictionary<Guid, Pen>();
        foreach (var route in Layout.Routes)
        {
            if (route.Edge.CallerId == selection || route.Edge.CalleeId == selection) continue;
            DrawRoute(route, selection is null ? Normal : Muted);
        }
        if (selection is not null)
        {
            foreach (var route in Layout.Routes)
            {
                if (route.Edge.CallerId == selection)
                {
                    neighbors[route.Edge.CalleeId] = Outgoing;
                    DrawRoute(route, Outgoing);
                }
                else if (route.Edge.CalleeId == selection)
                {
                    neighbors[route.Edge.CallerId] = Incoming;
                    DrawRoute(route, Incoming);
                }
            }
        }
        foreach (var (node, rect) in Layout.Boxes.Values)
        {
            if (!visible.Intersects(rect)) continue;
            var selected = node.ProcedureId == selection;
            var pen = selected ? Selection : neighbors.GetValueOrDefault(node.ProcedureId, Border);
            context.DrawRectangle(selected ? SelectedBrush : NodeBrush, pen, rect, 6, 6);
            var length = (int) ((rect.Width - 20) / 7.5);
            var name = node.Name.Length > length ? node.Name[..(length - 1)] + "…" : node.Name;
            DrawText(context, name, rect.Position + new Vector(10, 7), Brushes.White);
            DrawText(context, node.Address, rect.Position + new Vector(10, 27), Brushes.LightSteelBlue);
        }

        void DrawRoute(CallGraphLayout.Route route, Pen pen)
        {
            var geometry = PathFor(route);
            if (visible.Intersects(geometry.Bounds)) context.DrawGeometry(pen.Brush, pen, geometry);
        }
    }

    private static void DrawText(DrawingContext context, string value, Point position, IBrush brush) =>
        context.DrawText(new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("monospace"), 12, brush), position);

    private Point? dragStart;
    private Vector dragOffset;
    private bool panning;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var position = e.GetPosition(this) / Zoom;
        var box = Layout.Boxes.Values.FirstOrDefault(b => b.Bounds.Contains(position));
        if (box is null && scroller is not null)
        {
            dragStart = e.GetPosition(scroller);
            dragOffset = scroller.Offset;
            panning = false;
            e.Pointer.Capture(this);
        }
        else SetCurrentValue(SelectedNodeProperty, box?.Node);
        Focus();
        if (box is not null && e.ClickCount == 2 && OpenCommand?.CanExecute(null) == true) OpenCommand.Execute(null);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragStart is not { } start || scroller is null) return;
        Vector delta = start - e.GetPosition(scroller);
        panning |= delta.Length > 3;
        if (panning) scroller.Offset = dragOffset + delta;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (dragStart is null) return;
        if (!panning) SetCurrentValue(SelectedNodeProperty, null);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        dragStart = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || scroller is null) return;
        zoomAnchor = e.GetPosition(scroller);
        SetCurrentValue(ZoomProperty, Zoom * (e.Delta.Y > 0 ? 1.2 : 1 / 1.2));
        zoomAnchor = null;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Add or Key.OemPlus) SetCurrentValue(ZoomProperty, Zoom * 1.2);
        else if (e.Key is Key.Subtract or Key.OemMinus) SetCurrentValue(ZoomProperty, Zoom / 1.2);
        else if (e.Key == Key.D0 && e.KeyModifiers.HasFlag(KeyModifiers.Control)) SetCurrentValue(ZoomProperty, 1d);
        else if (e.Key == Key.Enter && OpenCommand?.CanExecute(null) == true) OpenCommand.Execute(null);
        else if (e.Key is Key.Left or Key.Up or Key.Right or Key.Down)
        {
            var boxes = Layout.Boxes.Values;
            if (SelectedNode is null || !Layout.Boxes.TryGetValue(SelectedNode.ProcedureId, out var current))
                SetCurrentValue(SelectedNodeProperty, boxes.MinBy(b => b.Bounds.Top)?.Node);
            else
            {
                var horizontal = e.Key is Key.Left or Key.Right;
                var sign = e.Key is Key.Left or Key.Up ? -1 : 1;
                double Score(CallGraphLayout.Box box)
                {
                    var delta = box.Bounds.Center - current.Bounds.Center;
                    var forward = sign * (horizontal ? delta.X : delta.Y);
                    return forward <= 1 ? double.PositiveInfinity : forward + 2 * Math.Abs(horizontal ? delta.Y : delta.X);
                }
                var next = boxes.MinBy(Score);
                if (next is not null && double.IsFinite(Score(next))) SetCurrentValue(SelectedNodeProperty, next.Node);
            }
        }
        else return;
        e.Handled = true;
    }
}
