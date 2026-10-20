namespace Basalt.Workspace.HotReload;

/// <summary>How an attempt to apply the edits to the running program ended.</summary>
public enum HotReloadOutcome
{
    /// <summary>The running program now has the new code.</summary>
    Applied,

    /// <summary>Nothing that reaches the program changed since the last apply.</summary>
    NoChanges,

    /// <summary>The edit cannot be applied to a running program; <see cref="HotReloadResult.RestartReason"/> says why.</summary>
    NeedsRestart,

    /// <summary>The code does not compile, so there is nothing to apply.</summary>
    CompileErrors,

    /// <summary>The program has not connected, or has ended.</summary>
    NotConnected,

    /// <summary>The program refused the update, or did not answer it in time.</summary>
    AgentFailed,

    /// <summary>
    /// The session cannot be used for this run, for the reason in <see cref="HotReloadResult.DisabledReason"/>.
    /// Only a restart makes it usable again.
    /// </summary>
    Disabled,
}

/// <summary>Why an edit needs the program restarted.</summary>
public enum HotReloadRestartReason
{
    /// <summary>Something outside the bodies of methods and accessors changed.</summary>
    DeclarationsChanged,

    /// <summary>A source file was added to the project or removed from it.</summary>
    DocumentsAddedOrRemoved,

    /// <summary>
    /// An edited body is a constructor or holds a construct that is not applied while running: a lambda, a
    /// query, an Async or Iterator method, a Static local, On Error or Resume, an anonymous type, a generic
    /// method or type, Yield or Await.
    /// </summary>
    UnsupportedMethod,

    /// <summary>The compiler could not produce the update.</summary>
    EmitFailed,

    /// <summary>
    /// Something the project is compiled with changed: its references, a project it references, or its compiler
    /// options. Code in other projects is not applied by this session.
    /// </summary>
    ReferencesOrOptionsChanged,
}

/// <summary>
/// Why a session cannot be used. Nothing here is worded for the user: the words come from the reason, and the
/// <c>Detail</c> next to it is the one argument they take (a path, a diagnostic, an exception text).
/// </summary>
public enum HotReloadDisabledReason
{
    /// <summary>The baseline was never started, or is not ready; a defect of the caller.</summary>
    NotInitialized,

    /// <summary>The project is not Visual Basic.</summary>
    NotVisualBasic,

    /// <summary>A source file on disk is not what the build read (Detail: its path).</summary>
    SourceChangedAfterBuild,

    /// <summary>A source file the build read is no longer on disk (Detail: its path).</summary>
    SourceMissing,

    /// <summary>None of the project's files is listed in the PDB under its path, so none can be checked.</summary>
    SourcesNotListed,

    /// <summary>The compilation has errors the build did not (Detail: the first diagnostics).</summary>
    LaunchCompilationHasErrors,

    /// <summary>The compilation was made with other constants or options than the build (Detail: which).</summary>
    BuildOptionsDiffer,

    /// <summary>Roslyn could not build the baseline (Detail: the exception text).</summary>
    BaselineFailed,

    /// <summary>The initialization was cancelled.</summary>
    Cancelled,

    /// <summary>An update got no answer in time, so what the program holds is unknown.</summary>
    AgentDidNotAnswer,
}

/// <summary>
/// The outcome of an apply. <see cref="Detail"/> is raw diagnostic, exception text or a path; the words the user
/// reads come from the outcome and the reasons.
/// </summary>
public sealed record HotReloadResult(
    HotReloadOutcome Outcome,
    IReadOnlyList<string> UpdatedMembers,
    HotReloadRestartReason? RestartReason,
    string? Detail,
    HotReloadDisabledReason? DisabledReason = null);

/// <summary>
/// A session that cannot be prepared: the Shell words it from the reason. <see cref="Exception.Message"/> is the
/// reason's name, for logs.
/// </summary>
public sealed class HotReloadUnavailableException(HotReloadUnavailableReason reason, string? detail)
    : InvalidOperationException(reason.ToString())
{
    public HotReloadUnavailableReason Reason { get; } = reason;

    /// <summary>The path or the raw compiler text the reason's words take.</summary>
    public string? Detail { get; } = detail;
}

/// <summary>Why a session could not be prepared.</summary>
public enum HotReloadUnavailableReason
{
    /// <summary>The build has no portable PDB to diff against (Detail: the assembly's path).</summary>
    NoPortablePdb,

    /// <summary>The PDB does not record the compiler options, or the record cannot be read, so nothing can say a compilation is the program's.</summary>
    BuildOptionsUnreadable,

    /// <summary>The agent did not compile, which is a defect here (Detail: the compiler's errors).</summary>
    AgentDidNotCompile,
}
