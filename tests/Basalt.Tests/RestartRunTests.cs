using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// Debug > Restart on a program started without debugging: it is stopped, its end is waited for, and it is built
/// and run again. The terminal is faked as in ConsoleProjectRunTests, so the timing of the stop is the test's.
/// </summary>
public sealed class RestartRunTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-restart-run-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string WriteConsoleProject()
    {
        var path = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(path, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "Program.vb"),
            "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");
        return path;
    }

    /// <summary>A terminal run that ends when stopped, or ignores the stop as a hung program would.</summary>
    private sealed class FakeRun(bool endsWhenStopped) : IProgramRun
    {
        public int ProcessId => 4242;

        public bool IsRunning { get; private set; } = true;

        public int StopCalls { get; private set; }

        public event EventHandler<int>? Exited;

        public event EventHandler? Closed;

        public void Stop()
        {
            StopCalls++;
            if (!endsWhenStopped) return;

            // Ended a moment later, as a killed process is: Restart has to wait for it, not assume it.
            _ = Task.Delay(100).ContinueWith(_ =>
            {
                IsRunning = false;
                Exited?.Invoke(this, 137);
            }, TaskScheduler.Default);
        }

        public void CloseTab() => Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Hands out a new run for each tab asked for, and keeps them in order.</summary>
    private sealed class RecordingWindow(bool runsEndWhenStopped)
    {
        public List<FakeRun> Runs { get; } = [];

        public Task<IProgramRun> OpenTabAsync(
            string title,
            string program,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environment)
        {
            var run = new FakeRun(runsEndWhenStopped);
            Runs.Add(run);
            return Task.FromResult<IProgramRun>(run);
        }
    }

    [AvaloniaFact]
    public async Task RestartStopsTheProgramWaitsForItsEndAndRunsItAgain()
    {
        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteConsoleProject());
        var window = new RecordingWindow(runsEndWhenStopped: true);
        viewModel.RunInTerminal = window.OpenTabAsync;
        await viewModel.RunCommand.ExecuteAsync(null);

        var restarted = await viewModel.RestartRunAsync();

        Assert.True(restarted);
        Assert.Equal(2, window.Runs.Count);
        Assert.Equal(1, window.Runs[0].StopCalls);
        Assert.False(window.Runs[0].IsRunning);
        Assert.True(viewModel.IsRunning);
        Assert.Equal(Localizer.Get(StringKeys.StatusRunning), viewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task AProgramThatDoesNotStopIsNotStartedASecondTime()
    {
        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteConsoleProject());
        var window = new RecordingWindow(runsEndWhenStopped: false);
        viewModel.RunInTerminal = window.OpenTabAsync;
        viewModel.RestartStopTimeout = TimeSpan.FromMilliseconds(300);
        await viewModel.RunCommand.ExecuteAsync(null);

        var restarted = await viewModel.RestartRunAsync();

        Assert.False(restarted);
        Assert.Single(window.Runs);
        Assert.Equal(Localizer.Get(StringKeys.StatusRestartStopTimedOut), viewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task NothingRunningMeansNothingIsRestarted()
    {
        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteConsoleProject());
        var window = new RecordingWindow(runsEndWhenStopped: true);
        viewModel.RunInTerminal = window.OpenTabAsync;

        var restarted = await viewModel.RestartRunAsync();

        Assert.False(restarted);
        Assert.Empty(window.Runs);
    }
}
