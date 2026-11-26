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
    private readonly List<DiagnosticInfo> diagnostics = [];
    private int omitted;
    private bool hasErrors;

    public CancellationToken Cancellation { get; set; }
    public Action<string>? StageChanged { get; set; }
    public IProgressIndicator Progress => this;
    public bool HasErrors { get { lock (gate) return hasErrors; } }

    public (DiagnosticInfo[] Items, int Omitted) Snapshot()
    {
        lock (gate)
            return (diagnostics.ToArray(), omitted);
    }

    private void Log(string severity, string message, string? location = null)
    {
        Console.Error.WriteLine($"[{severity}] {location} {message}");
        lock (gate)
        {
            hasErrors |= severity == "error";
            if (diagnostics.Count < 256)
                diagnostics.Add(new(severity, message.Length > 2048 ? message[..2048] + " [truncated]" : message, location));
            else
                ++omitted;
        }
    }

    public void Info(string message) => Log("info", message);
    public void Info(string message, params object[] args) => Info(string.Format(message, args));
    public void Info(ICodeLocation location, string message) => Log("info", message, location.Text);
    public void Info(ICodeLocation location, string message, params object[] args) => Info(location, string.Format(message, args));
    public void Warn(string message) => Log("warning", message);
    public void Warn(string message, params object[] args) => Warn(string.Format(message, args));
    public void Warn(ProgramAddress address, string message) => Log("warning", message, address.Address.ToString());
    public void Warn(ICodeLocation location, string message) => Log("warning", message, location.Text);
    public void Warn(ICodeLocation location, string message, params object[] args) => Warn(location, string.Format(message, args));
    public void Error(string message) => Log("error", message);
    public void Error(string message, params object[] args) => Error(string.Format(message, args));
    public void Error(ProgramAddress address, string message) => Log("error", message, address.Address.ToString());
    public void Error(ICodeLocation location, string message) => Log("error", message, location.Text);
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
    public void Error(ScriptError error) => Error(new NullCodeLocation(error.FileName), error.Exception, error.Message);
    public bool IsCanceled() => Cancellation.IsCancellationRequested;
    public void OnProcedureFound(Reko.Core.Program program, Address address) { }
    public ICodeLocation CreateAddressNavigator(IReadOnlyProgram program, Address address) => new NullCodeLocation(address.ToString());
    public ICodeLocation CreateProcedureNavigator(IReadOnlyProgram program, Procedure procedure) => new NullCodeLocation(procedure.Name);
    public ICodeLocation CreateBlockNavigator(IReadOnlyProgram program, Block block) => new NullCodeLocation(block.Id);
    public ICodeLocation CreateStatementNavigator(IReadOnlyProgram program, Statement statement) => new NullCodeLocation(statement.Address.ToString());
    public ICodeLocation CreateJumpTableNavigator(IReadOnlyProgram program, IProcessorArchitecture architecture,
        Address jump, Address? vector, int stride) => new NullCodeLocation(jump.ToString());
    public void SetCaption(string caption) => StageChanged?.Invoke(caption);
    public void ShowStatus(string caption) => StageChanged?.Invoke(caption);
    public void ShowProgress(string caption, int numerator, int denominator) => StageChanged?.Invoke(caption);
    public void ShowProgress(int numerator, int denominator) { }
    public void Advance(int count) { }
    public void Finish() { }
}
