using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.HotReload;

namespace Basalt.Tests;

/// <summary>
/// Hot Reload for Run Without Debugging, through the view model: a program started with Run takes the edit a save
/// writes, and says so in the Output panel. The processes are real; only the terminal tab of a console run is
/// faked, as in ConsoleProjectRunTests.
/// </summary>
public sealed class HotReloadRunTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-hot-reload-run-").FullName;

    public void Dispose() => HotReloadTestSupport.DeleteQuietly(_root);

    private static string L(string key, params object[] args) => Localizer.Get(key, args);

    private string ProgramPath => Path.Combine(_root, "App", "Program.vb");

    private string LibraryPath => Path.Combine(_root, "Lib", "Lib.vb");

    private string WriteProject(bool withLibrary = false, int runtimeMajor = 10)
    {
        // Side by side: a project inside another's folder would take its files in with the default globbing.
        Directory.CreateDirectory(Path.GetDirectoryName(ProgramPath)!);
        var path = Path.Combine(_root, "App", "Hot.vbproj");
        var libraryReference = withLibrary ? "<ItemGroup><ProjectReference Include=\"../Lib/Lib.vbproj\" /></ItemGroup>" : "";
        File.WriteAllText(path, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{runtimeMajor}.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
              {libraryReference}
            </Project>
            """);
        File.WriteAllText(ProgramPath, HotReloadTestSupport.ProgramSource(withLibrary ? "Return LibValues.Value()" : "Return 1"));

        if (!withLibrary) return path;

        Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath)!);
        File.WriteAllText(Path.Combine(_root, "Lib", "Lib.vbproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{runtimeMajor}.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(LibraryPath, LibrarySource(1));

        return path;
    }

    private static string LibrarySource(int value) => $"""
        Public Module LibValues
            Public Function Value() As Integer
                Return {value}
            End Function
        End Module
        """;

    /// <summary>Waits for a condition while letting the interface thread's posted work run, as the window would.</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();

        while (clock.Elapsed < limit)
        {
            Dispatcher.UIThread.RunJobs();

            if (condition()) return true;

            await Task.Delay(50);
        }

        Dispatcher.UIThread.RunJobs();

        return condition();
    }

    private static bool Printed(MainWindowViewModel viewModel, string text) =>
        viewModel.BuildOutput.ToArray().Any(line => line.Contains(text, StringComparison.Ordinal));

    private static async Task WaitForOutputAsync(MainWindowViewModel viewModel, string text)
    {
        var printed = await WaitUntilAsync(() => Printed(viewModel, text), Patience);

        Assert.True(printed, $"'{text}' never reached the Output panel. It holds:\n{string.Join("\n", viewModel.BuildOutput)}");
    }

    /// <summary>Starts the program with Run and waits until it printed its first value and hot reload is connected.</summary>
    private async Task<MainWindowViewModel> RunAndConnectAsync(bool withLibrary = false, int runtimeMajor = 10)
    {
        var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteProject(withLibrary, runtimeMajor));
        await viewModel.OpenFileAsync(withLibrary ? LibraryPath : ProgramPath);

        await viewModel.RunCommand.ExecuteAsync(null);

        await WaitForOutputAsync(viewModel, "value=1");
        var connected = await WaitUntilAsync(() => viewModel.HotReloadIsConnectedForTests == true, Patience);
        Assert.True(connected, "Hot reload never connected. Output:\n" + string.Join("\n", viewModel.BuildOutput));

        return viewModel;
    }

    private static async Task SaveEditAsync(MainWindowViewModel viewModel, string computeBody)
    {
        viewModel.ActiveDocument!.Text = HotReloadTestSupport.ProgramSource(computeBody);

        await viewModel.SaveCommand.ExecuteAsync(null);
    }

    [AvaloniaTheory(Timeout = 240_000)]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ASaveIsAppliedToTheRunningProgramAndReportedInOutput(int runtimeMajor)
    {
        Assert.SkipWhen(runtimeMajor > Environment.Version.Major, "This case belongs to the newer SDK test profile.");
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime(runtimeMajor) is null, $"No .NET {runtimeMajor} runtime was found.");

        using var viewModel = await RunAndConnectAsync(runtimeMajor: runtimeMajor);

        await SaveEditAsync(viewModel, "Return 2");

        await WaitForOutputAsync(viewModel, "value=2");
        var applied = $"[hot reload] {L(StringKeys.HotReloadApplied, "Program.Compute")}";
        await WaitForOutputAsync(viewModel, applied);
        Assert.Contains(applied, viewModel.BuildOutput);
        Assert.True(await WaitUntilAsync(
            () => viewModel.StatusMessage == L(StringKeys.HotReloadApplied, "Program.Compute"), Patience),
            "The applied hot reload was not reported in the status bar.");
        Assert.Equal(L(StringKeys.HotReloadApplied, "Program.Compute"), viewModel.StatusMessage);

        // The second edit is made against what the first left in the program, not against the build.
        await SaveEditAsync(viewModel, "Return 3");
        await WaitForOutputAsync(viewModel, "value=3");

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task AnEditThatCannotBeAppliedSaysSoPointsToRestartAndTheProgramKeepsRunning()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = await RunAndConnectAsync();

        // A new method is a change of the program's shape, which a running program cannot take.
        viewModel.ActiveDocument!.Text = HotReloadTestSupport
            .ProgramSource("Return 1")
            .Replace("Function Compute", "Function Extra() As Integer\n        Return 0\n    End Function\n\n    Function Compute", StringComparison.Ordinal);
        await viewModel.SaveCommand.ExecuteAsync(null);

        var reason = L(StringKeys.HotReloadReasonDeclarations);
        await WaitForOutputAsync(viewModel, $"[hot reload] {L(StringKeys.HotReloadNeedsRestart, reason)}");
        Assert.Equal(L(StringKeys.HotReloadNeedsRestart, reason), viewModel.StatusMessage);
        Assert.True(viewModel.IsRunning);
        Assert.True(viewModel.HotReloadIsConnectedForTests);

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task ASaveInAProjectTheProgramReferencesSaysItNeedsARestart()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = await RunAndConnectAsync(withLibrary: true);

        viewModel.ActiveDocument!.Text = LibrarySource(2);
        await viewModel.SaveCommand.ExecuteAsync(null);

        // Silence would read as "applied": the library is not part of what the running program can take.
        var reason = L(StringKeys.HotReloadReasonReferences);
        await WaitForOutputAsync(viewModel, $"[hot reload] {L(StringKeys.HotReloadNeedsRestart, reason)}");
        Assert.True(viewModel.IsRunning);
        Assert.DoesNotContain(viewModel.BuildOutput.ToArray(), line => line.Contains("value=2", StringComparison.Ordinal));

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task TheProgramLaunchesWithoutWaitingForTheBaselineToBeBuilt()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteProject());
        await viewModel.OpenFileAsync(ProgramPath);

        // The baseline is held back until the test lets it go; a run that built it before launching would never
        // get as far as printing.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.HotReloadInitializationGateForTests = () => release.Task;

        await viewModel.RunCommand.ExecuteAsync(null);

        await WaitForOutputAsync(viewModel, "value=1");
        Assert.False(release.Task.IsCompleted);
        Assert.True(viewModel.IsRunning);

        // A save made while the baseline is pending waits for it, then applies.
        await SaveEditAsync(viewModel, "Return 2");
        release.SetResult();

        await WaitForOutputAsync(viewModel, "value=2");
        Assert.Contains($"[hot reload] {L(StringKeys.HotReloadApplied, "Program.Compute")}", viewModel.BuildOutput);

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task CodeThatDoesNotCompileIsReportedAndLeavesTheProgramAlone()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = await RunAndConnectAsync();

        await SaveEditAsync(viewModel, "Return missing");

        // The first diagnostic is named, so the person knows where to look before opening Problems.
        await WaitForOutputAsync(viewModel, "BC30451");
        var line = viewModel.BuildOutput.ToArray().First(candidate => candidate.Contains("BC30451", StringComparison.Ordinal));
        Assert.StartsWith("[hot reload]", line, StringComparison.Ordinal);
        Assert.True(viewModel.IsRunning);

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task TheSessionEndsWithTheRunAndASaveAfterwardsIsIgnored()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = await RunAndConnectAsync();

        viewModel.StopRunCommand.Execute(null);
        Assert.Null(viewModel.HotReloadIsConnectedForTests);

        var outputLines = viewModel.BuildOutput.Count;
        await SaveEditAsync(viewModel, "Return 2");
        await Task.Delay(500);
        Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain(viewModel.BuildOutput.ToArray().Skip(outputLines), line => line.Contains("[hot reload]", StringComparison.Ordinal));
    }

    /// <summary>A terminal run that stays running, and the environment the tab was asked to start it with.</summary>
    private sealed class FakeRun : IProgramRun
    {
        public int ProcessId => 4242;

        public bool IsRunning => true;

        public event EventHandler<int>? Exited;

        public event EventHandler? Closed;

        public void Stop()
        {
            Exited?.Invoke(this, 137);
            Closed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class RecordingWindow
    {
        public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];

        public Task<IProgramRun> OpenTabAsync(
            string title,
            string program,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environment)
        {
            Environments.Add(environment);

            return Task.FromResult<IProgramRun>(new FakeRun());
        }
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task AConsoleRunInDebugIsStartedWithTheHotReloadEnvironment()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteProject());
        var window = new RecordingWindow();
        viewModel.RunInTerminal = window.OpenTabAsync;

        await viewModel.RunCommand.ExecuteAsync(null);

        var environment = Assert.Single(window.Environments);
        Assert.NotNull(environment);
        Assert.True(environment.ContainsKey(HotReloadAgent.PipeVariable), string.Join("\n", viewModel.BuildOutput));
        Assert.Equal("debug", environment[HotReloadAgent.ModifiableAssembliesVariable]);

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact(Timeout = 240_000)]
    public async Task AConsoleRunInReleaseGetsNoHotReloadEnvironment()
    {
        Assert.SkipWhen(HotReloadTestSupport.FindRuntime() is null, "No .NET 10 runtime was found.");

        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(WriteProject());
        viewModel.Configuration = "Release";
        var window = new RecordingWindow();
        viewModel.RunInTerminal = window.OpenTabAsync;

        await viewModel.RunCommand.ExecuteAsync(null);

        var environment = Assert.Single(window.Environments);
        Assert.False(environment?.ContainsKey(HotReloadAgent.PipeVariable) ?? false);
        Assert.False(environment?.ContainsKey(HotReloadAgent.ModifiableAssembliesVariable) ?? false);
        Assert.DoesNotContain(viewModel.BuildOutput, line => line.Contains("[hot reload]", StringComparison.Ordinal));

        viewModel.StopRunCommand.Execute(null);
    }
}
