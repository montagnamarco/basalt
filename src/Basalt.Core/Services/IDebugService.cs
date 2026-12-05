namespace Basalt.Core.Services;

/// <summary>
/// A place to stop.
///
/// <paramref name="Condition"/> is an expression in the language of the file;
/// <paramref name="HitCount"/> stops only from the nth hit onwards. Both are
/// evaluated by the debugger, not here.
/// </summary>
public sealed record Breakpoint(
    string FilePath,
    int Line,
    bool Enabled = true,
    string? Condition = null,
    int? HitCount = null);

public sealed record StackFrame(string Method, string? FilePath, int Line)
{
    public string? ModuleId { get; init; }
    public string? DebugDocumentPath { get; init; }

    /// <summary>The published stop this event frame belongs to; ordinary stack-list entries may omit it.</summary>
    public DebugStopContext? StopContext { get; init; }
}
public sealed record VariableValue(string Name, string Value, string Type, bool HasChildren)
{
    /// <summary>
    /// The debugger's handle for the children, zero when there are none. It is
    /// only valid while the program stays paused where it was read.
    /// </summary>
    public int Reference { get; init; }
}

/// <summary>
/// Managed debugging. The intended implementation uses netcoredbg through the
/// Debug Adapter Protocol, so that it stays identical on all three platforms.
/// </summary>
public interface IDebugService
{
    Task LaunchAsync(string assemblyPath, string? workingDirectory = null, CancellationToken ct = default);
    Task AttachAsync(int processId, CancellationToken ct = default);
    Task SetBreakpointsAsync(string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken ct = default);
    Task ContinueAsync(CancellationToken ct = default);

    /// <summary>
    /// Stops a running program where it is.
    ///
    /// The way into a program that is not going to reach a breakpoint on its
    /// own — one waiting on a window, or looping longer than expected.
    /// </summary>
    Task PauseAsync(CancellationToken ct = default);
    Task StepOverAsync(CancellationToken ct = default);
    Task StepIntoAsync(CancellationToken ct = default);
    Task StepOutAsync(CancellationToken ct = default);
    Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default);
    Task<IReadOnlyList<VariableValue>> GetLocalsAsync(int frameIndex, CancellationToken ct = default);
    Task<string?> EvaluateAsync(string expression, int frameIndex, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);

    event EventHandler<StackFrame>? Paused;
    event EventHandler? Resumed;
    event EventHandler<int>? Exited;
}
