using Basalt.Core.Localization;
using Basalt.Workspace;
using Basalt.Workspace.HotReload;

namespace Basalt.Shell.ViewModels;

/// <summary>
/// Running a console program in a terminal tab, where the person can type to it.
/// </summary>
/// <remarks>
/// The run path in <c>MainWindowViewModel.Execution.cs</c> decides which run a project gets. This file starts the
/// terminal run and keeps it: IsRunning, Stop and the status messages follow it as they follow the redirected run.
/// </remarks>
public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Opens a terminal tab for a console program. Set by the window, which owns the tabs.
    /// </summary>
    /// <remarks>
    /// Null where there is no window, as in the tests. A console program then runs as every other program does,
    /// with its output in the Output panel, so nothing depends on a window being there.
    /// </remarks>
    public RunInTerminalHandler? RunInTerminal { get; set; }

    /// <summary>The program running in a terminal tab, when the last run was a console program.</summary>
    private IProgramRun? _consoleRun;

    /// <summary>True while a program started in a terminal tab has not ended.</summary>
    private bool ConsoleRunIsRunning => _consoleRun is { IsRunning: true };

    /// <summary>
    /// Starts the built console program in a new terminal tab titled with the project's name.
    /// </summary>
    /// <remarks>
    /// The arguments are those of the redirected run, so both kinds of run start the same program the same way.
    /// The tab stays open after the program ends, and the exit code arrives through the same handler as the
    /// redirected run's, so the status reads the same.
    /// </remarks>
    private async Task RunConsoleProjectAsync(
        RunInTerminalHandler runInTerminal,
        string projectPath,
        ProjectRunCommand command,
        int generation,
        HotReloadRun? hotReload,
        IReadOnlyDictionary<string, string>? environment)
    {
        var title = Path.GetFileNameWithoutExtension(projectPath);

        IProgramRun run;
        try
        {
            run = await runInTerminal(title, command.Program, command.Arguments, command.WorkingDirectory,
                    LaunchEnvironment(environment))
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            DiscardHotReload(hotReload);
            StatusMessage = Localizer.Get(StringKeys.StatusStartFailed, ex.Message);
            AppendOutput(StatusMessage);
            return;
        }

        // The tab says why the program did not start; the next run asks for a new tab.
        if (run.ProcessId < 0)
        {
            DiscardHotReload(hotReload);
            StatusMessage = Localizer.Get(StringKeys.StatusRunInTerminalFailed);
            AppendOutput(StatusMessage);
            return;
        }

        // Subscribed before anything else is set: the exit of a program that fails at once is raised as soon as
        // it is seen, and the run must hear of it.
        BeginHotReload(hotReload, generation);
        _consoleRun = run;
        run.Exited += (_, code) => OnRunExited(code, generation);
        run.Closed += (_, _) => OnConsoleTabClosed(generation);

        IsRunning = true;
        StatusMessage = Localizer.Get(StringKeys.StatusRunning);
    }

    /// <summary>
    /// The tab was closed. Closing it ends a program still running in it, so the run is reported stopped, as Stop
    /// would have reported it.
    /// </summary>
    private void OnConsoleTabClosed(int generation) => OnUiThread(() =>
    {
        EndHotReloadOf(generation);

        // A run that already ended said how it ended, and a newer run owns the status: neither is overwritten.
        if (generation != _runGeneration || !IsRunning) return;

        _stoppedRunGeneration = generation;
        IsRunning = false;
        StatusMessage = Localizer.Get(StringKeys.StatusStopped);
    });

    /// <summary>Ends a console program running in a terminal tab. The tab stays, showing how it ended.</summary>
    private void StopConsoleRun() => _consoleRun?.Stop();

    /// <summary>
    /// The language the .NET CLI reports in, as the redirected run sets it. A language the user chose stays. The
    /// variables of a run's hot reload are added to it.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? LaunchEnvironment(
        IReadOnlyDictionary<string, string>? launchEnvironment = null)
    {
        var environment = new Dictionary<string, string>();

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DotnetProcess.LanguageVariable)))
            environment[DotnetProcess.LanguageVariable] = Localizer.InterfaceLanguage;

        if (launchEnvironment is not null)
        {
            foreach (var (name, value) in launchEnvironment) environment[name] = value;
        }

        return environment.Count == 0 ? null : environment;
    }

    private static IReadOnlyDictionary<string, string> MergeLaunchEnvironment(
        IReadOnlyDictionary<string, string> profile, IReadOnlyDictionary<string, string> hotReload)
    {
        var environment = new Dictionary<string, string>(profile,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (name, value) in hotReload)
            environment[name] = value;

        return environment;
    }
}
