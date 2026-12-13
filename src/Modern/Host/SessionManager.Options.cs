using Reko.Core.Configuration;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private OptionChoice[]? picModels;

    private OptionChoice[] PicModels()
    {
        if (picModels is not null) return picModels;
        // The optional Crownking database lives in the engine bundle, outside the UI and host assemblies.
        try
        {
            var type = runtime.GetType("Reko.Libraries.Microchip.PICCrownking,Reko.Libraries.Microchip.Utils");
            var database = type.GetMethod("GetDB")?.Invoke(null, null);
            if (database is not null && type.GetMethod("EnumPICList", Type.EmptyTypes)?.Invoke(database, null) is IEnumerable<string> names)
                return picModels = names.Where(name => name.StartsWith("PIC16") || name.StartsWith("PIC18"))
                    .Order(StringComparer.Ordinal).Select(name => new OptionChoice(name, name)).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or TypeLoadException or System.Reflection.TargetInvocationException)
        {
            Console.Error.WriteLine($"PIC model database unavailable: {ex.Message}");
        }
        return picModels = [];
    }

    private ProcessorSettings DescribeProcessor(ArchitectureDefinition? definition)
    {
        if (definition is null) return new([], []);
        var options = definition.Options.Where(option => option.Name is not null && option.Choices.Length > 0)
            .Select(option => new AnalysisSetting(option.Name!, option.Text ?? option.Name!,
                option.Choices.Select(choice => new OptionChoice(choice.Value ?? "", choice.Text ?? choice.Value ?? "")).ToArray(),
                option.Description, option.Required)).ToList();
        if (definition.Name == "x86-real-16")
            options.Add(new("Emulate8087", "Emulate 8087 FPU", [new("true", "Yes"), new("false", "No")],
                "Recognize interrupts used for 8087 emulation. Enabled by default."));
        if (definition.Name == "pic")
        {
            options.Add(new("Model", "PIC model", PicModels(), "Requires the Microchip Crownking database.", true));
            options.Add(new("execution_mode", "Execution mode", [new("Traditional", "Traditional"), new("Extended", "Extended (PIC18)")]));
        }
        var models = definition.Models.Values.Select(model => new ProcessorModel(model.Name!,
            model.Options.ToDictionary(option => option.Text!, option => option.Value ?? ""))).ToArray();
        return new(options, models);
    }

    private static Dictionary<string, AnalysisSetting[]> DescribePlatforms(IConfigurationService configuration)
    {
        var result = new Dictionary<string, AnalysisSetting[]>();
        foreach (var platform in configuration.GetEnvironments())
        {
            if (platform.Options.TryGetValue("versionDependentLibraries", out var value)
                && value is Dictionary<string, object> versions)
            {
                var choices = versions.OrderBy(p => p.Key).Select(p => new OptionChoice(p.Key, $"Kickstart {p.Key}",
                    string.Join(", ", (IEnumerable<object>)p.Value))).ToArray();
                result[platform.Name!] = [new("Kickstart", "Kickstart version", choices)];
            }
        }
        return result;
    }

    private static Dictionary<string, string> ReadOptions(IEnumerable<AnalysisSetting> settings,
        Dictionary<string, object>? saved, IReadOnlyDictionary<string, string>? edits)
    {
        var result = new Dictionary<string, string>();
        if (saved is not null)
        {
            foreach (var setting in settings)
            {
                var value = saved.FirstOrDefault(p => string.Equals(p.Key, setting.Name, StringComparison.OrdinalIgnoreCase)).Value?.ToString();
                if (value is not null && setting.Choices.Any(choice => choice.Value == value))
                    result[setting.Name] = value;
            }
        }
        if (edits is not null)
            foreach (var (key, value) in edits) result[key] = value;
        return result;
    }

    private static Dictionary<string, string>? ValidateOptions(IEnumerable<AnalysisSetting> settings,
        IReadOnlyDictionary<string, string>? requested)
    {
        if (requested is null) return null;
        var result = new Dictionary<string, string>();
        foreach (var (name, value) in requested)
        {
            if (!settings.Any(item => item.Name == name && item.Choices.Any(choice => choice.Value == value)))
                throw new RequestException("InvalidProgramProperties", $"Unsupported value for option '{name}'. Use a listed choice.");
            result.Add(name, value);
        }
        if (result.ContainsKey("execution_mode") && !result.ContainsKey("Model"))
            throw new RequestException("InvalidProgramProperties", "Choose a PIC model before selecting an execution mode.");
        if (result.TryGetValue("execution_mode", out var mode) && mode == "Extended"
            && result.GetValueOrDefault("Model")?.StartsWith("PIC18", StringComparison.Ordinal) != true)
            throw new RequestException("InvalidProgramProperties", "Extended execution requires a PIC18 model.");
        return result;
    }

    private static Dictionary<string, object> EngineOptions(IReadOnlyDictionary<string, string> values,
        Dictionary<string, object>? existing = null)
    {
        var options = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
            foreach (var (key, value) in existing) options[key] = value;
        foreach (var (key, value) in values) options[key] = value;
        return options;
    }
}
