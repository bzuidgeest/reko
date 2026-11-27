using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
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

    public CallGraphControl() => Focusable = true;
    static CallGraphControl() => AffectsRender<CallGraphControl>(NodesProperty, EdgesProperty, SelectedNodeProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NodesProperty || change.Property == EdgesProperty)
        {
            if (attached)
            {
                if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= CollectionChanged;
                if (change.NewValue is INotifyCollectionChanged current) current.CollectionChanged += CollectionChanged;
            }
            InvalidateMeasure();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        if (Nodes is INotifyCollectionChanged nodes) nodes.CollectionChanged += CollectionChanged;
        if (Edges is INotifyCollectionChanged edges) edges.CollectionChanged += CollectionChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Nodes is INotifyCollectionChanged nodes) nodes.CollectionChanged -= CollectionChanged;
        if (Edges is INotifyCollectionChanged edges) edges.CollectionChanged -= CollectionChanged;
        attached = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    private static Rect NodeBounds(int index) => new(20 + index % 3 * 260, 20 + index / 3 * 90, 220, 54);
    protected override Size MeasureOverride(Size availableSize) =>
        new(800, Math.Max(180, (Nodes.Count() + 2) / 3 * 90 + 40));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(new SolidColorBrush(Color.Parse("#19212B")), new Rect(Bounds.Size));
        var nodes = Nodes.ToArray();
        var positions = nodes.Select((node, index) => (node.ProcedureId, Bounds: NodeBounds(index)))
            .ToDictionary(item => item.ProcedureId, item => item.Bounds);
        var edgePen = new Pen(Brushes.SlateGray, 1);
        foreach (var edge in Edges)
        {
            if (!positions.TryGetValue(edge.CallerId, out var caller) || !positions.TryGetValue(edge.CalleeId, out var callee)) continue;
            var start = new Point(caller.Center.X, caller.Bottom);
            var end = new Point(callee.Center.X, callee.Top);
            var middle = new Point(end.X, (start.Y + end.Y) / 2);
            context.DrawLine(edgePen, start, new Point(start.X, middle.Y));
            context.DrawLine(edgePen, new Point(start.X, middle.Y), middle);
            context.DrawLine(edgePen, middle, end);
            context.DrawLine(edgePen, end, end + new Vector(-4, -7));
            context.DrawLine(edgePen, end, end + new Vector(4, -7));
        }
        for (var index = 0; index < nodes.Length; ++index)
        {
            var node = nodes[index];
            var rectangle = NodeBounds(index);
            var selected = SelectedNode?.ProcedureId == node.ProcedureId;
            context.DrawRectangle(new SolidColorBrush(Color.Parse(selected ? "#254D72" : "#263646")),
                new Pen(selected ? Brushes.DeepSkyBlue : Brushes.SlateGray, selected ? 2 : 1), rectangle, 4, 4);
            var name = node.Name.Length > 28 ? node.Name[..25] + "..." : node.Name;
            DrawText(context, name, rectangle.Position + new Vector(8, 7), Brushes.White);
            DrawText(context, node.Address, rectangle.Position + new Vector(8, 28), Brushes.LightSteelBlue);
        }
    }

    private static void DrawText(DrawingContext context, string value, Point position, IBrush brush) =>
        context.DrawText(new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("monospace"), 12, brush), position);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var position = e.GetPosition(this);
        var nodes = Nodes.ToArray();
        for (var index = 0; index < nodes.Length; ++index)
        {
            if (!NodeBounds(index).Contains(position)) continue;
            SetCurrentValue(SelectedNodeProperty, nodes[index]);
            Focus();
            if (e.ClickCount == 2 && OpenCommand?.CanExecute(null) == true) OpenCommand.Execute(null);
            e.Handled = true;
            break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var nodes = Nodes.ToArray();
        if (nodes.Length == 0) return;
        var index = Math.Max(0, Array.FindIndex(nodes, node => node.ProcedureId == SelectedNode?.ProcedureId));
        var delta = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -3, Key.Down => 3, _ => 0 };
        if (delta != 0)
        {
            SetCurrentValue(SelectedNodeProperty, nodes[Math.Clamp(index + delta, 0, nodes.Length - 1)]);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && OpenCommand?.CanExecute(null) == true)
        {
            OpenCommand.Execute(null);
            e.Handled = true;
        }
    }
}
