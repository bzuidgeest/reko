using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

internal sealed class GraphvizCallGraphLayout(string? executable = null) : ICallGraphLayout
{
    private const double Margin = 24;
    private const int Height = 52;
    private static int Width(CallGraphNode node) =>
        Math.Clamp(24 + 8 * Math.Max(node.Name.Length, node.Address.Length), 144, 240);

    public async Task<CallGraphLayout> CreateAsync(CallGraphNode[] nodes, CallGraphEdge[] edges, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var indices = nodes.Select((node, i) => (node.ProcedureId, i)).ToDictionary(p => p.ProcedureId, p => p.i);
        var neighbors = nodes.Select(_ => new List<int>()).ToArray();
        // Keep only edges whose endpoints are both present on the loaded pages.
        var calls = edges.Where(e => indices.ContainsKey(e.CallerId) && indices.ContainsKey(e.CalleeId)).Distinct().ToArray();
        foreach (var call in calls)
        {
            var a = indices[call.CallerId];
            var b = indices[call.CalleeId];
            neighbors[a].Add(b);
            neighbors[b].Add(a);
        }

        // Send one digraph per connected component in a single dot invocation. Packing
        // locally keeps a single large component from widening every column of isolates.
        var groups = new List<List<int>>();
        var seen = new bool[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            if (seen[i] || neighbors[i].Count == 0) continue;
            var group = new List<int> { i };
            seen[i] = true;
            for (int j = 0; j < group.Count; j++)
            {
                foreach (var next in neighbors[group[j]])
                {
                    if (seen[next]) continue;
                    seen[next] = true;
                    group.Add(next);
                }
            }
            groups.Add(group);
        }

        var input = new StringBuilder();
        var outgoing = calls.ToLookup(e => indices[e.CallerId]);
        foreach (var group in groups.OrderByDescending(g => g.Count))
        {
            token.ThrowIfCancellationRequested();
            input.AppendLine("strict digraph { graph [rankdir=TB, nodesep=0.5, ranksep=1, splines=spline];")
                 .AppendLine("node [shape=box, fixedsize=true, label=\"\", height=0.722222];");
            // Only generated IDs and dimensions cross the process boundary.
            foreach (var i in group)
                input.AppendLine(CultureInfo.InvariantCulture, $"n{i} [width={Width(nodes[i]) / 72.0}];");
            foreach (var i in group)
                foreach (var call in outgoing[i])
                    input.AppendLine(CultureInfo.InvariantCulture, $"n{i} -> n{indices[call.CalleeId]};");
            input.AppendLine("}");
        }

        var result = new CallGraphLayout();
        double x = Margin, y = Margin, rowHeight = 0, right = 0;
        Point Place(double width, double height, double gap)
        {
            if (x > Margin && x + width > 1160)
            {
                x = Margin;
                y += rowHeight + 48;
                rowHeight = 0;
            }
            var origin = new Point(x, y);
            rowHeight = Math.Max(rowHeight, height);
            right = Math.Max(right, x + width);
            x += width + gap;
            return origin;
        }

        if (input.Length > 0)
        {
            var output = await RunDotAsync(input.ToString(), token).ConfigureAwait(false);
            var reader = new Utf8JsonReader(output, new JsonReaderOptions { AllowMultipleValues = true });
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                using var document = JsonDocument.ParseValue(ref reader);
                var graph = document.RootElement;
                var bb = graph.GetProperty("bb").GetString()!.Split(',');
                var origin = Place(Number(bb[2]), Number(bb[3]), 64);
                ReadComponent(graph, nodes, origin, Number(bb[3]), result);
            }
        }
        for (int i = 0; i < nodes.Length; i++)
        {
            if (seen[i]) continue;
            var width = Width(nodes[i]);
            result.Boxes.Add(nodes[i].ProcedureId, new(nodes[i], new Rect(Place(width, Height, Margin), new Size(width, Height))));
        }
        if (result.Boxes.Count != nodes.Length || result.Routes.Count != calls.Length)
            throw new InvalidDataException("Graphviz returned an incomplete graph.");
        result.Extent = new(right + Margin, y + rowHeight + Margin);
        return result;
    }

    private static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    private static void ReadComponent(JsonElement graph, CallGraphNode[] nodes, Point origin, double height, CallGraphLayout layout)
    {
        // json0 positions are in points with Y increasing upwards.
        Point Map(string pair)
        {
            var parts = pair.Split(',');
            return new(origin.X + Number(parts[0]), origin.Y + height - Number(parts[1]));
        }

        var ids = new Dictionary<int, Guid>();
        foreach (var vertex in graph.GetProperty("objects").EnumerateArray())
        {
            var node = nodes[int.Parse(vertex.GetProperty("name").GetString()!.AsSpan(1), CultureInfo.InvariantCulture)];
            ids.Add(vertex.GetProperty("_gvid").GetInt32(), node.ProcedureId);
            var center = Map(vertex.GetProperty("pos").GetString()!);
            var width = Width(node);
            layout.Boxes.Add(node.ProcedureId, new(node, new Rect(center.X - width / 2, center.Y - Height / 2, width, Height)));
        }
        foreach (var edge in graph.GetProperty("edges").EnumerateArray())
        {
            var call = new CallGraphEdge(ids[edge.GetProperty("tail").GetInt32()], ids[edge.GetProperty("head").GetInt32()]);
            // e,x,y is the arrow tip, then the start and one control/control/end triple per cubic.
            var points = edge.GetProperty("pos").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (points.Length < 5 || (points.Length - 2) % 3 != 0 || !points[0].StartsWith("e,", StringComparison.Ordinal))
                throw new InvalidDataException("Expected a directed Graphviz spline.");
            var segments = new CallGraphLayout.Segment[(points.Length - 2) / 3];
            for (int i = 0; i < segments.Length; i++)
            {
                int p = 2 + i * 3;
                segments[i] = new(Map(points[p + 2]), Map(points[p]), Map(points[p + 1]));
            }
            layout.Routes.Add(new(call, Map(points[1]), segments, Map(points[0][2..])));
        }
    }

    private static string FindDot()
    {
        if (Environment.GetEnvironmentVariable("REKO_GRAPHVIZ_DOT") is { Length: > 0 } path) return path;
        var name = OperatingSystem.IsWindows() ? "dot.exe" : "dot";
        var bundled = Path.Combine(AppContext.BaseDirectory, "graphviz", "bin", name);
        return File.Exists(bundled) ? bundled : name;
    }

    private async Task<byte[]> RunDotAsync(string input, CancellationToken token)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable ?? FindDot(), "-Tjson0")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            }
        };
        try { process.Start(); }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Install Graphviz or set REKO_GRAPHVIZ_DOT to the dot executable.", ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var registration = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { } // Already exited.
        });
        using var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output);
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(input).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException) { /* dot closed its input. Report its diagnostic below. */ }
        await Task.WhenAll(read, errors, process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new TimeoutException("Graphviz exceeded the 60-second layout limit.");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Graphviz exited with code {process.ExitCode}. {(await errors).Trim()}");
        return output.ToArray();
    }
}
