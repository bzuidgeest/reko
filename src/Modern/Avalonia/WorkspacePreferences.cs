using System.Text.Json;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

public sealed record RecentInput(string Path, RawImageOptions? Raw = null, string? Assembler = null, string? AssemblerLoadAddress = null, string[]? Fragments = null);

public sealed class WorkspacePreferences
{
    private readonly string path;
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public WorkspacePreferences(string path)
    {
        this.path = path;
        if (File.Exists(path))
            Data = JsonSerializer.Deserialize<PreferencesData>(File.ReadAllText(path), json)
                ?? throw new InvalidDataException($"Invalid workspace preferences: {path}");
        if (Data.HiddenStartProjects is null || Data.RecentInputs is null || Data.RecentInputs.Any(item => item is null || string.IsNullOrWhiteSpace(item.Path))
            || Data.Theme is not ("System" or "Light" or "Dark")
            || !double.IsFinite(Data.Width) || Data.Width < 800 || Data.Width > 16384
            || !double.IsFinite(Data.Height) || Data.Height < 500 || Data.Height > 16384
            || Data.Layout is { } layout && (layout.Content is null || layout.Windows is null || layout.Pinned is null))
            throw new InvalidDataException($"Invalid workspace preferences: {path}");
    }

    public PreferencesData Data { get; private set; } = new();

    private IEnumerable<RecentInput> ExceptInput(RecentInput input)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Data.RecentInputs.Where(item => !string.Equals(item.Path, input.Path, comparison)
            || !(item.Fragments ?? []).SequenceEqual(input.Fragments ?? []));
    }

    public void Remember(RecentInput input, Guid? sessionId = null)
    {
        Data = Data with
        {
            RecentInputs = ExceptInput(input).Prepend(input).Take(9).ToArray(),
            HiddenStartProjects = Data.HiddenStartProjects.Where(id => id != sessionId).ToArray()
        };
        Save();
    }

    public void RemoveFromStart(RecentInput input, Guid? sessionId)
    {
        Data = Data with
        {
            RecentInputs = ExceptInput(input).ToArray(),
            HiddenStartProjects = sessionId is { } id
                ? Data.HiddenStartProjects.Append(id).Distinct().ToArray() : Data.HiddenStartProjects
        };
        Save();
    }

    public void UpdateWindow(string theme, double width, double height, bool maximized)
    {
        Data = Data with { Theme = theme, Width = width, Height = height, Maximized = maximized };
        Save();
    }

    // The Forms Find strings dialog's most recently used search areas ("FindStringsDialog/AreasMru").
    public void RememberSearchArea(string areas)
    {
        var items = (Data.SearchAreas ?? []).Where(item => item != areas).Prepend(areas).Take(10).ToArray();
        Data = Data with { SearchAreas = items };
        Save();
    }

    public void UpdateAppearance(Dictionary<string, PaneStyle> styles, Dictionary<string, string> shortcuts)
    {
        Data = Data with { Styles = styles, Shortcuts = shortcuts };
        Save();
    }

    public void UpdateLayout(LayoutState layout)
    {
        Data = Data with { Layout = layout };
        Save();
    }

    public void UpdateDiagnosticFilter(DiagnosticFilter filter)
    {
        Data = Data with { DiagnosticFilter = filter };
        Save();
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(Data, json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}

public sealed record PreferencesData
{
    public DiagnosticFilter DiagnosticFilter { get; init; } = new();
    public Dictionary<string, PaneStyle> Styles { get; init; } = [];
    public Dictionary<string, string> Shortcuts { get; init; } = [];
    public string Theme { get; init; } = "Dark";
    public double Width { get; init; } = 1280;
    public double Height { get; init; } = 850;
    public bool Maximized { get; init; }
    public IReadOnlyList<RecentInput> RecentInputs { get; init; } = [];
    public IReadOnlyList<Guid> HiddenStartProjects { get; init; } = [];
    public LayoutState? Layout { get; init; }
    public IReadOnlyList<string>? SearchAreas { get; init; }
}

public sealed record LayoutState(int Version, DockNodeState Content, IReadOnlyList<FloatingWindowState> Windows,
    IReadOnlyList<PinnedToolState> Pinned)
{
    public const int CurrentVersion = 1;
}

public sealed record DockNodeState(string Type, string? Id = null, string? Orientation = null, double Proportion = double.NaN,
    string? Alignment = null, string? Active = null, string? LayoutMode = null, IReadOnlyList<DockNodeState>? Children = null,
    IReadOnlyList<string>? Tools = null, IReadOnlyList<DocumentState>? Documents = null);

public sealed record DocumentState(string Id, string Title, DocumentDescriptor Descriptor, double X, double Y,
    double Width, double Height, string MdiState);

public sealed record FloatingWindowState(double X, double Y, double Width, double Height, DockNodeState Content);

public sealed record PinnedToolState(string Side, string Tool, string? Owner);
