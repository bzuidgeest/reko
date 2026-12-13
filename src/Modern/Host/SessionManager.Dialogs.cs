using System.Globalization;
using System.Reflection;
using System.Text;
using Reko.Core;
using Reko.Core.Configuration;
using Reko.Core.Loading;
using Reko.Core.Services;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private static ArchiveItem[] ReadArchive(IArchive archive)
    {
        int count = 0;
        ArchiveItem[] Read(IEnumerable<ArchiveDirectoryEntry> entries, int depth) =>
            entries.Select(entry =>
            {
                if (++count > 50000 || depth > 24)
                    throw new RequestException("ArchiveTooLarge", "The archive exceeds 50,000 entries or 24 folder levels.");
                return entry is ArchivedFolder folder
                    ? new ArchiveItem(entry.Name, null, 0, Read(folder.Entries, depth + 1))
                    : new ArchiveItem(entry.Name, archive.GetRootPath(entry), ((ArchivedFile) entry).Length, null);
            }).ToArray();
        return Read(archive.RootEntries, 0);
    }

    public Task<SymbolCatalog> GetSymbolSourcesAsync() => OnEngine(() =>
    {
        using var services = CreateServices(new EngineListener());
        var sources = services.RequireService<IConfigurationService>().GetSymbolSources();
        return new SymbolCatalog(sources.Select(s => new SymbolProvider(s.Name ?? "", s.Description ?? "")).ToArray(),
            InstalledAssemblies().Order().ToArray());
    });

    // Only host-installed plugins can be activated. Never load a client-supplied path or CLR type.
    private IEnumerable<string> InstalledAssemblies() =>
        Directory.EnumerateFiles(runtime.DirectoryPath, "*.dll").Select(path => Path.GetFileName(path));

    private IEnumerable<Type> SymbolClasses(string assembly)
    {
        if (!InstalledAssemblies().Contains(assembly))
            throw new RequestException("NoSymbolSource", "Select an assembly from the host engine directory.");
        try
        {
            return Assembly.LoadFrom(Path.Combine(runtime.DirectoryPath, assembly)).GetExportedTypes()
                .Where(t => typeof(ISymbolSource).IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters
                    && t.GetConstructor(Type.EmptyTypes) is not null).ToArray();
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or TypeLoadException or ReflectionTypeLoadException)
        {
            throw new RequestException("NoSymbolSource", $"Unable to inspect {assembly}: {ex.Message}");
        }
    }

    public Task<SymbolProvider[]> GetSymbolClassesAsync(SymbolAssembly request) => OnEngine(() =>
        SymbolClasses(request.FileName).Select(t => new SymbolProvider(t.FullName!, t.Name, request.FileName)).ToArray());

    // Forms' structure editor is a draft preview, independent of the program's inferred types.
    public Task<StructurePreview> PreviewStructureAsync(StructureDraft draft) => OnEngine(() =>
    {
        static long? Offset(string value)
        {
            var text = value.Trim();
            var sign = text.StartsWith('-') ? -1 : 1;
            if (sign < 0) text = text[1..];
            var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hex ? text[2..] : text, hex ? NumberStyles.HexNumber : NumberStyles.None,
                CultureInfo.InvariantCulture, out var offset) ? sign * (long) offset : null;
        }
        var name = string.IsNullOrWhiteSpace(draft.Name) ? "<no-name>" : draft.Name.Trim();
        var result = new StringBuilder().AppendLine($"struct {name} {{");
        foreach (var (field, offset) in draft.Fields.Select(f => (f, Offset(f.Offset))).OrderBy(pair => pair.Item2))
        {
            var address = offset is long n ? (n < 0 ? "-" : "") + $"0x{Math.Abs(n):X}" : "???";
            result.Append($"    {field.DataType} {field.Name};".PadRight(39)).AppendLine($" // {address}: {field.Description}");
        }
        return new StructurePreview(result.AppendLine("};").ToString());
    });
}
