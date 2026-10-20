using Basalt.Core.Localization;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// How long a restart waits for the stopped program to end before giving up. Killing a process returns before
    /// it is gone, and a console program in a terminal tab reports its end later still.
    /// </summary>
    internal TimeSpan RestartStopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RestartPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Stops the program started without debugging and runs it again, building first as Run does. Returns false
    /// when nothing was running, or when the program did not end in time and so was not started a second time.
    /// </summary>
    public async Task<bool> RestartRunAsync()
    {
        if (!IsRunning) return false;

        StopRun();

        // Run refuses to start while the old process is still seen running, so the restart waits for its end
        // instead of reporting "already running" for a program it has just stopped.
        if (!await WaitForRunToEndAsync().ConfigureAwait(true))
        {
            StatusMessage = Localizer.Get(StringKeys.StatusRestartStopTimedOut);
            AppendOutput(StatusMessage);
            return false;
        }

        await RunAsync().ConfigureAwait(true);
        return true;
    }

    private async Task<bool> WaitForRunToEndAsync()
    {
        var deadline = DateTime.UtcNow + RestartStopTimeout;

        while (_runService.IsRunning || ConsoleRunIsRunning || _sourceFileProcess is { HasExited: false })
        {
            if (DateTime.UtcNow >= deadline) return false;

            await Task.Delay(RestartPollInterval).ConfigureAwait(true);
        }

        return true;
    }
}
