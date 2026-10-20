using Basalt.Core.Localization;

namespace Basalt.Shell;

public partial class MainWindow
{
    /// <summary>
    /// Debug > Restart: ends what is running and starts it again the same way, rebuilding first. Breakpoints and
    /// watches belong to the IDE, not to the session, so the new session has them.
    /// </summary>
    /// <remarks>
    /// A debug session is restarted under the debugger; a program started without debugging is run again without
    /// it. This is also the way out when Hot Reload says an edit needs the program restarted.
    /// </remarks>
    private async Task RestartAsync()
    {
        if (_debug.IsRunning)
        {
            // An attached process and a debugged test were not started by F5: starting the startup project in
            // their place would restart something other than what is being debugged.
            if (_debug.DetachesOnStop || _debugTestRun is not null)
            {
                ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusRestartNotPossible);
                return;
            }

            await StopDebuggingAsync();
            await StartOrContinueDebuggingAsync();
            return;
        }

        if (!ViewModel.IsRunning)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusNothingToRestart);
            return;
        }

        await ViewModel.RestartRunAsync();
    }
}
