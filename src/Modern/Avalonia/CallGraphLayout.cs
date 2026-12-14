using Avalonia;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// Layout runs on a worker. All geometry is in unscaled Avalonia coordinates.
internal interface ICallGraphLayout
{
    Task<CallGraphLayout> CreateAsync(CallGraphNode[] nodes, CallGraphEdge[] edges, CancellationToken token);
}

internal sealed class CallGraphLayout
{
    internal sealed record Box(CallGraphNode Node, Rect Bounds);
    internal sealed record Route(CallGraphEdge Edge, Point Start, Segment[] Segments, Point Tip);
    internal readonly record struct Segment(Point End, Point? Control1 = null, Point? Control2 = null);

    internal Dictionary<Guid, Box> Boxes { get; } = [];
    internal List<Route> Routes { get; } = [];
    internal Size Extent { get; set; }
}
