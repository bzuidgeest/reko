using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using NUnit.Framework;
using Reko.Modern.Avalonia;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

[TestFixture]
public class CallGraphLayoutTests
{
    private static CallGraphNode Procedure(int i) => new(Guid.NewGuid(), $"fn_{i:X4}", $"0800:{i:X4}");

    [Test]
    public async Task RanksFollowCallsAcrossSharedAndSkippedLevels()
    {
        var root = Procedure(9);
        var left = Procedure(1);
        var right = Procedure(2);
        var leaf = Procedure(0);
        CallGraphNode[] nodes = [leaf, left, right, root];
        CallGraphEdge[] edges = [new(root.ProcedureId, left.ProcedureId), new(root.ProcedureId, right.ProcedureId),
            new(left.ProcedureId, leaf.ProcedureId), new(right.ProcedureId, leaf.ProcedureId), new(root.ProcedureId, leaf.ProcedureId)];
        var layout = await new GraphvizCallGraphLayout().CreateAsync(nodes, edges, default);
        Assert.That(layout.Routes, Has.Count.EqualTo(5));
        foreach (var route in layout.Routes)
        {
            var caller = layout.Boxes[route.Edge.CallerId].Bounds;
            var callee = layout.Boxes[route.Edge.CalleeId].Bounds;
            Assert.That(caller.Bottom, Is.LessThan(callee.Top));
            Assert.That(callee.Inflate(1).Contains(route.Tip), Is.True);
            Assert.That(route.Tip.Y, Is.GreaterThan(route.Segments[^1].End.Y));
        }
        Assert.That(layout.Boxes[left.ProcedureId].Bounds.Top, Is.EqualTo(layout.Boxes[right.ProcedureId].Bounds.Top));
    }

    [Test]
    public async Task RecursionCyclesAndUnconnectedProceduresFitWithoutOverlap()
    {
        var nodes = Enumerable.Range(0, 200).Select(Procedure).ToArray();
        var a = nodes[0].ProcedureId;
        var b = nodes[1].ProcedureId;
        var c = nodes[2].ProcedureId;
        var layout = await new GraphvizCallGraphLayout().CreateAsync(nodes, [new(a, b), new(b, a), new(c, c), new(a, b), new(a, Guid.NewGuid())], default);
        Assert.That(layout.Routes, Has.Count.EqualTo(3));
        Assert.That(layout.Routes.Single(r => r.Edge.CallerId == c).Segments.Length, Is.GreaterThan(1));
        Assert.That(layout.Extent.Width, Is.LessThan(1300));
        Assert.That(layout.Boxes, Has.Count.EqualTo(200));
        var boxes = layout.Boxes.Values.ToArray();
        for (int i = 0; i < boxes.Length; i++)
        {
            Assert.That(boxes.Skip(i + 1).Any(bx => bx.Bounds.Intersects(boxes[i].Bounds)), Is.False);
            Assert.That(boxes[i].Bounds.Right, Is.LessThan(layout.Extent.Width));
            Assert.That(boxes[i].Bounds.Bottom, Is.LessThan(layout.Extent.Height));
        }
    }

    [Test]
    public async Task DisconnectedCallsKeepTheirIdentityWithoutInterpretingNamesAsDot()
    {
        ICallGraphLayout engine = new GraphvizCallGraphLayout();
        var nodes = Enumerable.Range(0, 20).Select(Procedure).ToArray();
        nodes[0] = nodes[0] with { Name = "x\"; n3 -> n2; //\nβ" };
        var calls = Enumerable.Range(0, 10).Select(i =>
            new CallGraphEdge(nodes[2 * i].ProcedureId, nodes[2 * i + 1].ProcedureId)).ToArray();
        var layout = await engine.CreateAsync(nodes, calls, default);
        Assert.That(layout.Routes.Select(r => r.Edge), Is.EquivalentTo(calls));
        Assert.That(layout.Boxes[nodes[0].ProcedureId].Node.Name, Is.EqualTo(nodes[0].Name));
        foreach (var route in layout.Routes)
        {
            Assert.That(layout.Boxes[route.Edge.CalleeId].Bounds.Inflate(1).Contains(route.Tip), Is.True);
            Assert.That(route.Segments.All(s => s.Control1.HasValue && s.Control2.HasValue), Is.True);
        }
    }

    [Test]
    public async Task MissingDotDoesNotBlockIsolatesAndHasAnActionableErrorForEdges()
    {
        ICallGraphLayout engine = new GraphvizCallGraphLayout(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        var node = Procedure(1);
        var isolated = await engine.CreateAsync([node], [], default);
        Assert.That(isolated.Boxes, Has.Count.EqualTo(1));
        CallGraphEdge[] calls = [new(node.ProcedureId, node.ProcedureId)];
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => engine.CreateAsync([node], calls, default));
        Assert.That(error!.Message, Does.Contain("REKO_GRAPHVIZ_DOT"));
        Assert.ThrowsAsync<OperationCanceledException>(() => engine.CreateAsync([node], calls, new CancellationToken(true)));
    }

    [AvaloniaTest]
    public async Task MoreNodesRebuildsRoutesAndZoomPreservesHitTestingAndNavigation()
    {
        var root = Procedure(2);
        var leaf = Procedure(1);
        var nodes = new ObservableCollection<CallGraphNode> { root };
        var graph = new CallGraphControl { Nodes = nodes, Edges = new[] { new CallGraphEdge(root.ProcedureId, leaf.ProcedureId) } };
        var window = new Window { Content = new ScrollViewer { Content = graph }, Width = 600, Height = 500 };
        window.Show();
        try
        {
            async Task WaitForLayout(int count)
            {
                for (int i = 0; i < 200 && graph.Layout.Boxes.Count != count; i++) await Task.Delay(10);
                window.UpdateLayout();
                Assert.That(graph.Layout.Boxes, Has.Count.EqualTo(count));
            }
            await WaitForLayout(1);
            Assert.That(graph.Layout.Routes, Is.Empty);
            nodes.Add(leaf);
            await WaitForLayout(2);
            Assert.That(graph.Layout.Routes, Has.Count.EqualTo(1));
            graph.Zoom = 1.5;
            window.UpdateLayout();
            var point = graph.Layout.Boxes[leaf.ProcedureId].Bounds.Center * graph.Zoom;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.That(graph.SelectedNode, Is.EqualTo(leaf));
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            Assert.That(graph.SelectedNode, Is.EqualTo(root));
            graph.Zoom = 3;
            window.UpdateLayout();
            var viewer = (ScrollViewer) window.Content!;
            viewer.Offset = default;
            window.MouseDown(new(8, 200), MouseButton.Left);
            window.MouseMove(new(8, 120));
            window.MouseUp(new(8, 120), MouseButton.Left);
            Assert.That(viewer.Offset.Y, Is.GreaterThan(0));
            Assert.That(graph.SelectedNode, Is.EqualTo(root));
            window.MouseDown(new(8, 80), MouseButton.Left);
            window.MouseUp(new(8, 80), MouseButton.Left);
            Assert.That(graph.SelectedNode, Is.Null);
        }
        finally { window.Close(); }
    }
}
