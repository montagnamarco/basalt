using Basalt.Core.Localization;
using Basalt.Workspace.HotReload;

namespace Basalt.Shell.ViewModels;

/// <summary>
/// Hot Reload for Run Without Debugging: while a Visual Basic program started that way runs, saving a file of its
/// project applies the edit to the running program.
/// </summary>
/// <remarks>
/// The run prepares the session after its build and before it launches, which only reads files and opens a pipe,
/// and merges the session's environment into the launch. Compiling the project for the baseline follows the launch,
/// in the background. What cannot be applied is said in the Output panel, pointing to Debug > Restart. Nothing here
/// may fail or delay the run itself: any trouble turns hot reload off for that run with one line saying why.
/// </remarks>
public sealed partial class MainWindowViewModel
{
    private const string HotReloadPrefix = "[hot reload]";

    /// <summary>The configuration hot reload applies to: its build has the debug information a delta is made from.</summary>
    private const string HotReloadConfiguration = "Debug";

    /// <summary>Compiling the agent for a runtime that has none yet is the slow part; a run is not held up longer.</summary>
    private static readonly TimeSpan HotReloadPrepareLimit = TimeSpan.FromSeconds(60);

    // Read by the thread that saved a document, written on the interface thread.
    private volatile HotReloadRun? _hotReload;

    /// <summary>The run generation the current hot reload belongs to.</summary>
    private int _hotReloadGeneration;

    /// <summary>
    /// Prepares the hot reload of the run about to launch, or returns null when it does not apply (not a Visual
    /// Basic project, not Debug) or could not be prepared, in which case the Output panel says why.
    /// </summary>
    private async Task<HotReloadRun?> PrepareHotReloadAsync(
        string projectPath,
        string configuration,
        string builtAssembly)
    {
        var isVisualBasicProject = string.Equals(Path.GetExtension(projectPath), ".vbproj", StringComparison.OrdinalIgnoreCase);

        if (!isVisualBasicProject || !string.Equals(configuration, HotReloadConfiguration, StringComparison.Ordinal))
            return null;

        string reason;

        try
        {
            using var limit = new CancellationTokenSource(HotReloadPrepareLimit);
            var start = await Task
                .Run(() => HotReloadRun.PrepareAsync(_languageService, projectPath, builtAssembly, limit.Token))
                .ConfigureAwait(true);

            if (start.Run is not null) return start.Run;

            reason = DescribeStartFailure(start.Failure, null, null);
        }
        catch (OperationCanceledException)
        {
            reason = Localizer.Get(StringKeys.HotReloadOffTimedOut);
        }
        catch (HotReloadUnavailableException ex)
        {
            reason = DescribeUnavailable(ex);
        }
        catch (Exception ex)
        {
            // Whatever went wrong, the program still runs: hot reload is an extra.
            reason = ex.Message;
        }

        AppendOutput($"{HotReloadPrefix} {Localizer.Get(StringKeys.HotReloadOff, reason)}");

        return null;
    }

    private static string DescribeUnavailable(HotReloadUnavailableException ex) => ex.Reason switch
    {
        HotReloadUnavailableReason.NoPortablePdb => Localizer.Get(StringKeys.HotReloadOffNoPortablePdb, ex.Detail ?? ""),
        HotReloadUnavailableReason.BuildOptionsUnreadable => Localizer.Get(StringKeys.HotReloadWhyBuildOptionsUnreadable),
        _ => Localizer.Get(StringKeys.HotReloadOffAgentDidNotCompile, ex.Detail ?? ""),
    };

    private static string DescribeStartFailure(
        HotReloadStartFailure? failure,
        HotReloadDisabledReason? disabledReason,
        string? disabledDetail) => failure switch
    {
        HotReloadStartFailure.NoRuntime => Localizer.Get(StringKeys.HotReloadOffNoRuntime),
        HotReloadStartFailure.Disabled => DescribeDisabled(disabledReason, disabledDetail),
        _ => Localizer.Get(StringKeys.HotReloadOffProjectNotLoaded),
    };

    /// <summary>
    /// Makes a prepared hot reload the one of the run that has just been launched, and builds its baseline in the
    /// background from the solution taken at the launch (<see cref="HotReloadRun.TakeLaunchSnapshot"/>).
    /// </summary>
    private void BeginHotReload(HotReloadRun? run, int generation)
    {
        EndHotReload();

        if (run is null) return;

        _hotReload = run;
        _hotReloadGeneration = generation;
        DocumentSaved += OnDocumentSavedForHotReload;
        _ = InitializeHotReloadAsync(run);
    }

    /// <summary>Waits before building the baseline, so a test can see the program run without it.</summary>
    internal Func<Task>? HotReloadInitializationGateForTests { get; set; }

    private async Task InitializeHotReloadAsync(HotReloadRun run)
    {
        try
        {
            if (HotReloadInitializationGateForTests is { } gate) await gate().ConfigureAwait(false);

            var failure = await run.InitializeAsync().ConfigureAwait(false);

            if (failure is null) return;

            var reason = DescribeStartFailure(failure, run.DisabledReason, run.DisabledDetail);
            ReportHotReload(run, Localizer.Get(StringKeys.HotReloadOff, reason));
        }
        catch (OperationCanceledException)
        {
            // The run ended before its baseline was ready.
        }
        catch (Exception ex)
        {
            ReportHotReload(run, Localizer.Get(StringKeys.HotReloadOff, ex.Message));
        }
    }

    /// <summary>Ends the hot reload of the current run, if it has one.</summary>
    private void EndHotReload()
    {
        var run = _hotReload;

        if (run is null) return;

        _hotReload = null;
        DocumentSaved -= OnDocumentSavedForHotReload;
        DiscardHotReload(run);
    }

    /// <summary>Ends the hot reload when the run that ended is the one it belongs to; an older run's exit leaves it.</summary>
    private void EndHotReloadOf(int generation)
    {
        if (_hotReload is not null && _hotReloadGeneration == generation) EndHotReload();
    }

    /// <summary>Disposes a hot reload that was prepared but never became the run's, or that has ended.</summary>
    private static void DiscardHotReload(HotReloadRun? run)
    {
        if (run is null) return;

        _ = DisposeHotReloadAsync(run);
    }

    private static async Task DisposeHotReloadAsync(HotReloadRun run)
    {
        try
        {
            await run.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing is waiting on it, and the run it served is over.
        }
    }

    /// <summary>
    /// A document was written; raised on whatever thread saved it, the interface thread included. Everything past
    /// the file name moves to the thread pool: whether the file belongs to the run compares paths, and Roslyn is
    /// never asked on the interface thread.
    /// </summary>
    private void OnDocumentSavedForHotReload(object? sender, EventArgs e)
    {
        var run = _hotReload;

        if (run is null || sender is not EditorDocumentViewModel document) return;

        var path = document.FilePath;

        if (!path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)) return;

        var savedText = document.Text;
        _ = Task.Run(() => ApplySavedFileAsync(run, path, savedText));
    }

    private async Task ApplySavedFileAsync(HotReloadRun run, string path, string savedText)
    {
        try
        {
            var result = await run.ApplySavedAsync(path, savedText).ConfigureAwait(false);

            if (result is not null) ReportHotReload(run, DescribeHotReload(result));
        }
        catch (OperationCanceledException)
        {
            // The run ended while the edit waited.
        }
        catch (Exception ex)
        {
            ReportHotReload(run, Localizer.Get(StringKeys.HotReloadFailed, ex.Message));
        }
    }

    /// <summary>
    /// Says what an apply did, in the Output panel and the status bar. A result from a session whose run has ended
    /// is dropped: it would describe a program that is no longer there.
    /// </summary>
    private void ReportHotReload(HotReloadRun run, string? message)
    {
        if (message is null) return;

        OnUiThread(() =>
        {
            if (!ReferenceEquals(_hotReload, run) || _hotReloadGeneration != _runGeneration) return;

            StatusMessage = message;
            AppendOutput($"{HotReloadPrefix} {message}");
        });
    }

    /// <summary>The words for an apply's outcome; null when nothing reached the program and nothing is to be said.</summary>
    private static string? DescribeHotReload(HotReloadResult result) => result.Outcome switch
    {
        HotReloadOutcome.Applied => Localizer.Get(StringKeys.HotReloadApplied, string.Join(", ", result.UpdatedMembers)),
        HotReloadOutcome.CompileErrors => Localizer.Get(StringKeys.HotReloadCompileErrors, FirstLineOf(result.Detail)),
        HotReloadOutcome.NeedsRestart => Localizer.Get(StringKeys.HotReloadNeedsRestart, DescribeRestartReason(result)),
        HotReloadOutcome.NotConnected => Localizer.Get(StringKeys.HotReloadNotConnected),
        HotReloadOutcome.Disabled => Localizer.Get(StringKeys.HotReloadDisabled, DescribeDisabledReason(result)),
        HotReloadOutcome.AgentFailed => Localizer.Get(StringKeys.HotReloadAgentFailed, FirstLineOf(result.Detail)),
        _ => null,
    };

    private static string DescribeRestartReason(HotReloadResult result) => result.RestartReason switch
    {
        HotReloadRestartReason.DocumentsAddedOrRemoved => Localizer.Get(StringKeys.HotReloadReasonDocuments),
        HotReloadRestartReason.UnsupportedMethod => Localizer.Get(StringKeys.HotReloadReasonUnsupportedMethod),
        HotReloadRestartReason.ReferencesOrOptionsChanged => Localizer.Get(StringKeys.HotReloadReasonReferences),
        HotReloadRestartReason.EmitFailed => DescribeEmitFailure(result.Detail),
        _ => Localizer.Get(StringKeys.HotReloadReasonDeclarations),
    };

    private static string DescribeDisabledReason(HotReloadResult result) =>
        DescribeDisabled(result.DisabledReason, result.Detail);

    /// <summary>Why the session was turned off, in the IDE's words; the detail is the one argument they take.</summary>
    private static string DescribeDisabled(HotReloadDisabledReason? reason, string? detail)
    {
        var argument = FirstLineOf(detail);

        return reason switch
        {
            HotReloadDisabledReason.NotVisualBasic => Localizer.Get(StringKeys.HotReloadWhyNotVisualBasic),
            HotReloadDisabledReason.SourceChangedAfterBuild => Localizer.Get(StringKeys.HotReloadWhySourceChanged, argument),
            HotReloadDisabledReason.SourceMissing => Localizer.Get(StringKeys.HotReloadWhySourceMissing, argument),
            HotReloadDisabledReason.SourcesNotListed => Localizer.Get(StringKeys.HotReloadWhySourcesNotListed),
            HotReloadDisabledReason.LaunchCompilationHasErrors => Localizer.Get(StringKeys.HotReloadWhyLaunchErrors, argument),
            HotReloadDisabledReason.BuildOptionsDiffer => Localizer.Get(StringKeys.HotReloadWhyOptionsDiffer, argument),
            HotReloadDisabledReason.BaselineFailed => Localizer.Get(StringKeys.HotReloadWhyBaselineFailed, argument),
            HotReloadDisabledReason.Cancelled => Localizer.Get(StringKeys.HotReloadWhyCancelled),
            HotReloadDisabledReason.AgentDidNotAnswer => Localizer.Get(StringKeys.HotReloadWhyAgentDidNotAnswer),
            _ => Localizer.Get(StringKeys.HotReloadWhyNotInitialized),
        };
    }

    private static string DescribeEmitFailure(string? detail)
    {
        var reason = Localizer.Get(StringKeys.HotReloadReasonEmitFailed);
        var firstLine = FirstLineOf(detail);

        return firstLine.Length == 0 ? reason : $"{reason} ({firstLine})";
    }

    /// <summary>The first line of a diagnostic or exception text, which is the part that names the problem.</summary>
    private static string FirstLineOf(string? text) =>
        text?.Split('\n', 2)[0].Trim() ?? "";

    /// <summary>Whether the current run has a hot reload and its program has connected; null without one. For tests.</summary>
    internal bool? HotReloadIsConnectedForTests => _hotReload?.IsConnected;
}
