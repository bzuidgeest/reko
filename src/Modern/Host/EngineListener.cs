using System.Text;
using Reko.Core;
using Reko.Core.Output;
using Reko.Core.Scripts;
using Reko.Core.Services;
using Reko.Modern.Protocol;
using Reko.Services;

namespace Reko.Modern.Host;

internal sealed class EngineListener : IDecompilerEventListener, IProgressIndicator
{
    private readonly object gate = new();
    private sealed record Location(string Text, IReadOnlyProgram? Program, DiagnosticTarget Target) : ICodeLocation
    {
        public ValueTask NavigateTo() => ValueTask.CompletedTask;
    }

    private readonly List<(DiagnosticInfo Item, IReadOnlyProgram? Program)> diagnostics = [];
    private readonly Dictionary<IReadOnlyProgram, Guid> programs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, StringBuilder> output = new();
    private string[] files = [];
    private ProcedureInfo[]? indexedProcedures;
    private readonly Dictionary<(Guid Program, string Address), Guid> procedureIds = new();
    private int omitted;
    private bool hasErrors;
    private bool evaluatingReplacement;
    private ScriptError? evaluationError;

    // Python reports evaluation failures to the listener and returns an empty module.
    // Reject that replacement without marking the existing analysis as failed.
    public ScriptFile EvaluateReplacement(Func<ScriptFile?> load)
    {
        evaluatingReplacement = true;
        try
        {
            var script = load();
            if (evaluationError is { } error)
                throw new RequestException("ScriptError", $"{error.FileName} line {error.LineNumber}: {error.Exception.Message}");
            return script ?? throw new RequestException("UnsupportedInput", "No script loader recognizes this file.");
        }
        finally
        {
            evaluatingReplacement = false;
            evaluationError = null;
        }
    }

    public CancellationToken Cancellation { get; set; }
    public Action<string>? StageChanged { get; set; }
    public IProgressIndicator Progress => this;
    public bool HasErrors { get { lock (gate) return hasErrors; } }

    // Loading itself can produce diagnostics before the host has allocated program IDs.
    public void BindProject(Project project, ProgramInfo[] ids)
    {
        lock (gate)
        {
            programs.Clear();
            for (int i = 0; i < ids.Length; i++)
                programs[project.Programs[i]] = ids[i].Id;
            files = project.ScriptFiles.Select(file => file.Location.FilesystemPath)
                .Concat(project.MetadataFiles.Select(file => file.Location?.FilesystemPath).OfType<string>())
                .Distinct().ToArray();
        }
    }

    private string? ProjectPath(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var exact = files.FirstOrDefault(path => comparer.Equals(path, name));
        if (exact != null || Path.GetFileName(name) != name) return exact;
        var matches = files.Where(path => comparer.Equals(Path.GetFileName(path), name)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public DiagnosticReport Snapshot(ProcedureInfo[] procedures)
    {
        lock (gate)
        {
            var items = diagnostics.Select(entry =>
            {
                var (item, program) = entry;
                var target = item.Target;
                if (target is null && ProjectPath(item.Location) is { } path)
                    return item with { Target = new(DiagnosticKind.File, Path: path) };
                if (target is { Kind: DiagnosticKind.File })
                    return item with { Target = target with
                    {
                        Path = ProjectPath(target.Path),
                        Frames = target.Frames?.Select(frame => frame with { ProjectPath = ProjectPath(frame.FileName) }).ToArray()
                    }};
                if (target is null || program is null || !programs.TryGetValue(program, out var programId))
                    return item;
                Guid? procedureId = null;
                if (target.ProcedureAddress is { } address)
                {
                    // Polling a running job must not rebuild the procedure index on every request.
                    if (!ReferenceEquals(indexedProcedures, procedures))
                    {
                        procedureIds.Clear();
                        foreach (var procedure in procedures)
                            procedureIds[(procedure.ProgramId, procedure.Address)] = procedure.Id;
                        indexedProcedures = procedures;
                    }
                    if (procedureIds.TryGetValue((programId, address), out var id)) procedureId = id;
                }
                return item with { Target = target with { ProgramId = programId, ProcedureId = procedureId } };
            }).ToArray();
            return new(items, omitted, output.ToDictionary(pair => pair.Key, pair => pair.Value.ToString()));
        }
    }

    public void WriteOutput(string source, string text)
    {
        lock (gate)
        {
            if (!output.TryGetValue(source, out var buffer))
            {
                if (output.Count >= 16) return;
                output[source] = buffer = new();
            }
            buffer.Append(text);
            if (buffer.Length > 65536) buffer.Remove(0, buffer.Length - 65536);
        }
    }

    private void Log(string severity, string message, ICodeLocation? location = null)
    {
        Console.Error.WriteLine($"[{severity}] {location?.Text} {message}");
        var navigator = location as Location;
        lock (gate)
        {
            hasErrors |= severity == "error" && !evaluatingReplacement;
            if (diagnostics.Count < 256)
                diagnostics.Add((new(severity, message.Length > 2048 ? message[..2048] + " [truncated]" : message,
                    location?.Text, navigator?.Target), navigator?.Program));
            else
                ++omitted;
        }
    }

    public void Info(string message) => Log("info", message);
    public void Info(string message, params object[] args) => Info(string.Format(message, args));
    public void Info(ICodeLocation location, string message) => Log("info", message, location);
    public void Info(ICodeLocation location, string message, params object[] args) => Info(location, string.Format(message, args));
    public void Warn(string message) => Log("warning", message);
    public void Warn(string message, params object[] args) => Warn(string.Format(message, args));
    public void Warn(ProgramAddress address, string message) => Log("warning", message, CreateAddressNavigator(address.Program, address.Address));
    public void Warn(ICodeLocation location, string message) => Log("warning", message, location);
    public void Warn(ICodeLocation location, string message, params object[] args) => Warn(location, string.Format(message, args));
    public void Error(string message) => Log("error", message);
    public void Error(string message, params object[] args) => Error(string.Format(message, args));
    public void Error(ProgramAddress address, string message) => Log("error", message, CreateAddressNavigator(address.Program, address.Address));
    public void Error(ICodeLocation location, string message) => Log("error", message, location);
    public void Error(ICodeLocation location, string message, params object[] args) => Error(location, string.Format(message, args));
    public void Error(Exception exception, string message)
    {
        Console.Error.WriteLine(exception);
        Error($"{message}: {exception.Message}");
    }
    public void Error(Exception exception, string message, params object[] args) => Error(exception, string.Format(message, args));
    public void Error(ICodeLocation location, Exception exception, string message)
    {
        Console.Error.WriteLine(exception);
        Error(location, $"{message}: {exception.Message}");
    }
    public void Error(ICodeLocation location, Exception exception, string message, params object[] args) => Error(location, exception, string.Format(message, args));
    public void Error(ScriptError error)
    {
        if (evaluatingReplacement) evaluationError = error;
        var frames = error.StackFrames.Take(64)
            .Select(frame => new DiagnosticFrame(frame.FileName, frame.LineNumber, frame.MethodName)).ToArray();
        var target = new DiagnosticTarget(DiagnosticKind.File, Path: error.FileName, LineNumber: error.LineNumber, Frames: frames);
        Error(new Location(Path.GetFileName(error.FileName), null, target), error.Exception, error.Message);
    }
    public bool IsCanceled() => Cancellation.IsCancellationRequested;
    public void OnProcedureFound(Reko.Core.Program program, Address address) { }
    public ICodeLocation CreateAddressNavigator(IReadOnlyProgram program, Address address) =>
        new Location(address.ToString(), program, new(DiagnosticKind.Address, Address: address.ToString()));
    public ICodeLocation CreateProcedureNavigator(IReadOnlyProgram program, Procedure procedure) =>
        new Location(procedure.Name, program, new(DiagnosticKind.Procedure, Address: procedure.EntryAddress.ToString(),
            ProcedureAddress: procedure.EntryAddress.ToString()));
    public ICodeLocation CreateBlockNavigator(IReadOnlyProgram program, Block block) =>
        new Location(block.DisplayName, program, new(DiagnosticKind.Block, Address: block.Address.ToString(),
            ProcedureAddress: block.Procedure.EntryAddress.ToString(), BlockId: block.Id));
    public ICodeLocation CreateStatementNavigator(IReadOnlyProgram program, Statement statement) =>
        new Location(statement.Address.ToString(), program, new(DiagnosticKind.Statement, Address: statement.Address.ToString(),
            ProcedureAddress: statement.Block.Procedure.EntryAddress.ToString(), BlockId: statement.Block.Id));
    public ICodeLocation CreateJumpTableNavigator(IReadOnlyProgram program, IProcessorArchitecture architecture,
        Address jump, Address? vector, int stride) =>
        new Location(jump.ToString(), program, new(DiagnosticKind.JumpTable, Address: jump.ToString(),
            Architecture: architecture.Name, Vector: vector?.ToString(), Stride: stride));
    public void SetCaption(string caption) => StageChanged?.Invoke(caption);
    public void ShowStatus(string caption) => StageChanged?.Invoke(caption);
    public void ShowProgress(string caption, int numerator, int denominator) => StageChanged?.Invoke(caption);
    public void ShowProgress(int numerator, int denominator) { }
    public void Advance(int count) { }
    public void Finish() { }
}
