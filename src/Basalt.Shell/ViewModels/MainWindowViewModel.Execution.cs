using System.Runtime.InteropServices;
using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Workspace;
using Basalt.Workspace.HotReload;
using Basalt.Workspace.Projects;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ProjectBuildOutput? _builtOutput;

    // Replay both builds and clean operations to designers that were detached when they ran.
    private readonly Dictionary<string, (string? Assembly, long BuildId, bool Replayable)> _projectBuildOutputs =
        new(PathIdentity.Comparer);

    // Numbers the successful builds. A designer applies each id once, so the same build replayed to it is
    // not loaded twice, while a later build is loaded even when its output file has not changed.
    private long _successfulBuildCount;
    private event Action<string, string?, long>? ProjectOutputChanged;
    private event Action<string, string, long>? BuildWithoutDesignerOutput;
    private readonly Dictionary<string, (string Assembly, long BuildId)> _buildsWithoutDesignerOutput =
        new(PathIdentity.Comparer);

    /// <summary>
    /// Calls <paramref name="handler"/> with the project, its output assembly and the build id of each successful build.
    /// Immediately replays each project's last successful output. A
    /// failed build calls nobody, so a designer keeps the controls of the build it already has.
    /// </summary>
    public IDisposable SubscribeToSuccessfulBuilds(Action<string, string, long> handler)
    {
        var subscription = SubscribeToProjectOutputs((project, assembly, buildId) =>
        {
            if (assembly is not null && !_buildsWithoutDesignerOutput.ContainsKey(project))
                handler(project, assembly, buildId);
        });
        BuildWithoutDesignerOutput += handler;
        foreach (var (project, output) in _buildsWithoutDesignerOutput.ToArray())
            handler(project, output.Assembly, output.BuildId);

        return new Unsubscription(() =>
        {
            BuildWithoutDesignerOutput -= handler;
            subscription.Dispose();
        });
    }

    internal IDisposable SubscribeToProjectOutputs(Action<string, string?, long> handler)
    {
        ProjectOutputChanged += handler;
        foreach (var (project, output) in _projectBuildOutputs.ToArray())
        {
            if (output.Replayable)
                handler(project, output.Assembly, output.BuildId);
        }
        return new Unsubscription(() => ProjectOutputChanged -= handler);
    }

    internal bool IsDesignerBuildInvalidated(string projectPath, long buildId) =>
        _projectBuildOutputs.TryGetValue(PathIdentity.Canonical(projectPath), out var output)
        && output.BuildId == buildId && !output.Replayable;

    /// <summary>Raises a successful build as the build step does, for the designer's tests that replay or repeat one.</summary>
    internal void RaiseProjectBuiltForTests(string project, string assembly, long buildId) =>
        NotifyProjectBuilt(project, assembly, buildId);

    private void NotifyProjectBuilt(string project, string assembly, long buildId)
    {
        ProjectOutputChanged?.Invoke(project, assembly, buildId);
        UpdateAvaloniaPreviews(project, assembly, buildId);
    }

    private void ForgetRemovedBuildOutputs()
    {
        if (_builtOutput?.AssemblyPath is { } activeOutput && !File.Exists(activeOutput))
            _builtOutput = null;

        foreach (var (project, output) in _buildsWithoutDesignerOutput.ToArray())
        {
            if (!File.Exists(output.Assembly))
                _buildsWithoutDesignerOutput.Remove(project);
        }

        foreach (var (project, output) in _projectBuildOutputs.ToArray())
        {
            if (output.Assembly is null || File.Exists(output.Assembly))
                continue;

            InvalidateProjectBuildOutput(project);
        }
    }

    private void InvalidateConfigurationBuildOutputs()
    {
        // Returning to the same configuration must not revive work queued before the switch.
        _buildConfigurationGeneration++;
        _builtOutput = null;
        _buildsWithoutDesignerOutput.Clear();
        foreach (var (project, output) in _projectBuildOutputs.ToArray())
        {
            if (output.Assembly is not null)
                InvalidateProjectBuildOutput(project);
        }
    }

    private void InvalidateProjectBuildOutput(string project)
    {
        var buildId = ++_successfulBuildCount;
        _projectBuildOutputs[project] = (null, buildId, true);
        ProjectOutputChanged?.Invoke(project, null, buildId);
        InvalidateAvaloniaPreviews(project, buildId);
    }

    private sealed class Unsubscription(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }

    /// <summary>
    /// Build Solution: the solution file when a solution is open, so each of its projects is built; a project
    /// opened alone is built as itself.
    /// </summary>
    [RelayCommand]
    private async Task BuildAsync()
    {
        await BuildProjectAsync(wholeSolution: true).ConfigureAwait(true);
    }

    /// <summary>Build of the startup project alone, whatever solution is open. The project entries of the menu use it.</summary>
    public async Task BuildStartupProjectAsync()
    {
        await BuildProjectAsync().ConfigureAwait(true);
    }

    /// <summary>Clean and then build of the startup project alone.</summary>
    public Task RebuildStartupProjectAsync() => RebuildTargetAsync(wholeSolution: false);

    internal Task<bool> BuildProjectForTestsAsync() => BuildProjectAsync();

    /// <summary>How many builds were started, for the tests that check a rebuild builds once.</summary>
    internal int BuildStartsForTests { get; private set; }

    private async Task<bool> BuildProjectAsync(bool wholeSolution = false)
    {
        var projectPath = StartupProject;
        var solutionConfiguration = Configuration;
        var selection = CurrentBuildSelection(wholeSolution);
        var configuration = selection.Configuration;

        // "dotnet build" takes a solution file as well as a project, so a solution build names the .sln. Without a
        // startup project the solution is still built, and then no project's output is taken for the run.
        var target = selection.Target;
        if (target is null)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return false;
        }

        // One build waiting is enough: a second click while the first still
        // waits behind another build would only queue the same work twice.
        if (_buildQueued)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusBuildAlreadyWaiting, BuildGate.Holder ?? Localizer.Get(StringKeys.GateBuild));
            return false;
        }

        BeginBusy();

        // Tracked so the status bar can offer to stop it: a build that has
        // gone wrong is one the user wants to end, not wait out. Started
        // before the wait, so Stop also ends a build that is still queued.
        var operation = Operations.Start(Localizer.Get(StringKeys.StatusBuilding));
        IDisposable? gate = null;

        try
        {
            // Both write the same output folder, so a build the Immediate
            // window (or a test run, or another build) has under way is
            // waited for, and the status says for whom.
            try
            {
                gate = await BuildGate.AcquireAsync(
                    Localizer.Get(StringKeys.GateBuild),
                    holder =>
                    {
                        _buildQueued = true;
                        StatusMessage = Localizer.Get(StringKeys.StatusWaitingForBuild, holder);
                    },
                    operation.Token).ConfigureAwait(true);
            }
            finally
            {
                _buildQueued = false;
            }

            if (!CheckBuildSelection()) return false;

            _builtOutput = null;
            BuildOutput.Clear();
            Diagnostics.ReplaceAll(Diagnostics.Where(diagnostic =>
                diagnostic.Id == RoslynLanguageService.MissingReferencesDiagnosticId));
            StatusMessage = Localizer.Get(StringKeys.StatusBuilding);

            // The compiler reads the disk, not the editors. Without this a
            // control drawn in the designer and never saved was simply not in
            // the build: the window came up empty and nothing said why, which
            // looked like the designer having lost the work.
            await SaveAllAsync().ConfigureAwait(true);
            if (!CheckBuildSelection()) return false;

            // The build clears the explanations shown when the solution opened.
            var retargeting = await Compatibility.GetAsync(target, operation.Token).ConfigureAwait(true);
            if (!CheckBuildSelection()) return false;

            ReportWindowsDesktopAvailability(retargeting);
            ReportLegacyWindowsFormsProjects(retargeting);

            StatusMessage = Localizer.Get(StringKeys.StatusBuilding);
            BuildStartsForTests++;
            var result = await _buildService
                .BuildAsync(target, configuration, selection.Platform, operation.Token)
                .ConfigureAwait(true);
            if (!CheckBuildSelection()) return false;

            if (result.Succeeded)
            {
                if (_languageService.ReferenceWarnings.Count > 0)
                    await ReloadLanguageServiceAsync().ConfigureAwait(true);
                if (!CheckBuildSelection()) return false;

                ApplySuccessfulBuild(result, target, StartupProject);
            }

            foreach (var diagnostic in result.Diagnostics) Diagnostics.Add(diagnostic);

            var errors = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
            var warnings = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);

            StatusMessage = result.Succeeded
                ? Localizer.Get(StringKeys.StatusBuildSucceeded, result.Duration.TotalSeconds, warnings)
                : Localizer.Get(StringKeys.StatusBuildFailed, errors, warnings);

            // Whether the startup project or configuration changed while this
            // build was running is decided here, so a caller that only needs
            // "built and still the target" can rely on this return value.
            // RunBuiltProjectAsync asks once more because it can be reached
            // without a build of its own.
            return result.Succeeded && (projectPath is null || LaunchTargetIsCurrent(projectPath, solutionConfiguration));
        }
        catch (OperationCanceledException)
        {
            // Asked for, so it is reported as stopped rather than as a
            // failure the user has to look into.
            StatusMessage = Localizer.Get(StringKeys.StatusBuildStopped);
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusBuildInterrupted, ex.Message);
            return false;
        }
        finally
        {
            Operations.Finish(operation);
            gate?.Dispose();
            EndBusy();
        }

        bool CheckBuildSelection()
        {
            if (selection == CurrentBuildSelection(wholeSolution)) return true;

            if (selection.Generation == _solutionLoadGeneration)
                StatusMessage = Localizer.Get(StringKeys.StatusBuildSelectionChanged);
            return false;
        }
    }

    /// <summary>
    /// Builds the startup project and reports the assembly to debug.
    ///
    /// Returns null when the build failed or produced nothing to run, so the
    /// caller does not start a debugger against a stale assembly.
    /// </summary>
    public async Task<string?> BuildForDebuggingAsync()
    {
        if (StartupProject is null)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return null;
        }

        // BuildProjectAsync already checked the launch target is still the
        // one this call asked to build before returning true: checking again
        // here would be the second of three checks for one race.
        if (!await BuildProjectAsync().ConfigureAwait(true)) return null;
        if (CurrentBuildPlatformFailure is { } platformFailure)
        {
            StatusMessage = platformFailure;
            return null;
        }

        return _builtOutput?.AssemblyPath is { } assembly && File.Exists(assembly) ? assembly : null;
    }

    /// <summary>
    /// The configuration shared by build, run and editor project evaluation.
    /// </summary>
    public string Configuration { get; set; } = "Debug";

    /// <summary>The folder the debugged program should run in.</summary>
    public string? StartupDirectory => StartupProject is null
        ? null
        : Path.GetDirectoryName(Path.GetFullPath(StartupProject));

    [RelayCommand]
    private async Task RunAsync()
    {
        var projectPath = StartupProject;
        var configuration = Configuration;
        if (StartupProject is null)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return;
        }

        // Asked before building, not after: a build of a program that is
        // still running fails on Windows (the output is locked) and clears
        // the Problems list, only for the answer to be "already running".
        if (ReportIfAlreadyRunning() || ReportIfDebugging()) return;

        // Built before running: launching the build's own output, rather
        // than asking "dotnet run" to build again, means a build that failed
        // — or one whose target changed mid-build — never gets a process
        // started from a rebuild nobody saw the errors of.
        if (!await BuildProjectAsync().ConfigureAwait(true)) return;

        await RunBuiltProjectAsync(projectPath, configuration, withHotReload: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Says so and returns true when the application is already running.
    ///
    /// The single "already running" check, made before anything builds.
    /// Silence used to read as nothing having happened at all: F5 or the
    /// Play button appeared to do nothing instead of saying why. A run that
    /// slips in during a build is still refused: ProcessRunService.Start
    /// throws, and the failure is reported.
    /// </summary>
    internal bool ReportIfAlreadyRunning()
    {
        // A console program in its terminal tab is a running program too.
        if (!_runService.IsRunning && !ConsoleRunIsRunning) return false;

        StatusMessage = Localizer.Get(StringKeys.StatusAlreadyRunning);
        return true;
    }

    /// <summary>
    /// A debug session counts as the program running: building over the
    /// debuggee's output fails on locked files, or swaps the program under it.
    /// </summary>
    internal bool ReportIfDebugging()
    {
        if (IsDebuggingProbe?.Invoke() != true) return false;

        StatusMessage = Localizer.Get(StringKeys.StatusAlreadyRunning);
        return true;
    }

    internal async Task RunBuiltProjectAsync(
        string? expectedProject = null,
        string? expectedConfiguration = null,
        bool withHotReload = false)
    {
        if (StartupProject is null) return;
        var startup = StartupProject;
        var startupSelection = CurrentBuildSelection(wholeSolution: false);
        var launchOutput = _builtOutput;
        if (CurrentBuildPlatformFailure is { } platformFailure)
        {
            StatusMessage = platformFailure;
            AppendOutput(platformFailure);
            return;
        }

        // Read launch settings off the interface thread. The selection is
        // checked again after the asynchronous preparation and before launch.
        IReadOnlyList<string> compatibilityArguments;
        LaunchOptions? legacyProfile;
        try
        {
            compatibilityArguments = await Compatibility.GetArgumentsAsync(startup).ConfigureAwait(true);
            legacyProfile = await Task.Run(() => ProcessRunService.ReadLegacyLaunchProfile(startup)).ConfigureAwait(true);
            if (startupSelection.Platform is { } platform)
                compatibilityArguments = [.. compatibilityArguments, MsBuildBuildService.FormatPlatformArgument(platform)];
        }
        catch (Exception ex)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusStartFailed, ex.Message);
            AppendOutput(StatusMessage);
            return;
        }

        // A console program runs in a terminal tab, where the person can type to it. Read here, off the interface
        // thread, as the arguments above are, and only when there is a window to open the tab in.
        var runInTerminal = RunInTerminal;
        var console = runInTerminal is not null
            && await Task.Run(() => ConsoleProjects.IsConsole(startup)).ConfigureAwait(true);

        // Prepared here, with the other reads that await, because nothing may await between the checks below and
        // the start. Only a run without debugging asks for it, and one that does not go on to launch discards it.
        HotReloadRun? hotReload = null;
        var launchAssembly = launchOutput?.AssemblyPath;
        ProjectRunCommand command;
        if (launchOutput is not null)
            compatibilityArguments = await ProjectRunCommand.WithBuildOutputAsync(
                compatibilityArguments, launchOutput).ConfigureAwait(true);

        try
        {
            command = legacyProfile is null
                ? ProjectRunCommand.ForSdk(startup, startupSelection.Configuration, compatibilityArguments)
                : await ProjectRunCommand.ResolveLegacyAsync(
                    startup, startupSelection.Configuration, compatibilityArguments, legacyProfile).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusStartFailed, ex.Message);
            AppendOutput(StatusMessage);
            return;
        }

        if (withHotReload && launchAssembly is { } builtAssembly && File.Exists(builtAssembly))
        {
            hotReload = await PrepareHotReloadAsync(startup, startupSelection.Configuration, builtAssembly)
                .ConfigureAwait(true);
        }

        if (launchOutput != _builtOutput || startupSelection != CurrentBuildSelection(wholeSolution: false)
            || !LaunchTargetIsCurrent(expectedProject ?? startup, expectedConfiguration ?? Configuration))
        {
            DiscardHotReload(hotReload);
            return;
        }

        // Checked again after the build, not only before it: a run asked for while this build waited on the gate
        // passed the check in RunAsync, and must not start a second program next to the first. Nothing awaits between
        // this check and the start below, so no other run can start in the gap.
        if (ReportIfAlreadyRunning())
        {
            DiscardHotReload(hotReload);
            return;
        }

        if (_builtOutput?.AssemblyPath is not { } assembly || !File.Exists(assembly))
        {
            // The caller always builds first; this only happens when that
            // build produced no assembly at all, which it already reported.
            StatusMessage = Localizer.Get(StringKeys.StatusStartFailed, Localizer.Get(StringKeys.StatusNoBuildOutput));
            DiscardHotReload(hotReload);
            return;
        }

        // The solution the baseline is built from is the one at this point, before the program starts; the checks
        // above were the last await.
        hotReload?.TakeLaunchSnapshot();

        var environment = hotReload?.Environment;
        if (legacyProfile is not null)
        {
            environment = hotReload is null
                ? legacyProfile.Environment
                : MergeLaunchEnvironment(legacyProfile.Environment, hotReload.Environment);
        }

        if (console && runInTerminal is not null)
        {
            // The generation is taken as the redirected run takes its own below, so an exit from an earlier run is
            // recognised the same way whichever kind of run it was.
            await RunConsoleProjectAsync(runInTerminal, startup, command,
                ++_runGeneration, hotReload, environment).ConfigureAwait(true);
            return;
        }

        // Tagged with the generation that starts it, and attached before the
        // process starts: Process.Exited arrives on a threadpool thread and a
        // process that dies immediately could otherwise exit unheard. It also
        // arrives well after Stop asks the process to end, by when another
        // run may be the one anybody cares about.
        var generation = ++_runGeneration;
        var exited = MakeExitedHandler(generation);
        _runService.Exited += exited;

        try
        {
            _runService.Start(command, environment);
            BeginHotReload(hotReload, generation);

            IsRunning = true;
            StatusMessage = Localizer.Get(StringKeys.StatusRunning);
        }
        catch (Exception ex)
        {
            _runService.Exited -= exited;
            DiscardHotReload(hotReload);
            StatusMessage = Localizer.Get(StringKeys.StatusStartFailed, ex.Message);
            AppendOutput(StatusMessage);
        }
    }

    /// <summary>
    /// Runs the build's own output directly when no debug adapter is
    /// installed, instead of starting a debug session that has nothing to
    /// attach to.
    ///
    /// Returns true when it ran this way, so the one caller — F5 with no
    /// adapter on the machine — only has to update its own debug-state UI
    /// rather than repeat the adapter check itself.
    /// </summary>
    internal async Task<bool> RunWithoutDebuggerIfUnavailableAsync(string startupProject, string configuration)
    {
        if (Basalt.Workspace.Debugging.DebugAdapterLocator.Find() is not null) return false;

        WriteOutput(Localizer.Get(StringKeys.DebugRunWithoutAdapter));
        await RunBuiltProjectAsync(startupProject, configuration).ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// Bumps the run generation and wires its exit handler exactly as
    /// <see cref="RunBuiltProjectAsync"/> does once the process starts, but
    /// without launching one. Exit-race tests simulate several generations
    /// this way instead of racing real process timing.
    /// </summary>
    internal int StartRunGenerationForTests()
    {
        var generation = ++_runGeneration;
        _runService.Exited += MakeExitedHandler(generation);
        IsRunning = true;
        StatusMessage = Localizer.Get(StringKeys.StatusRunning);
        return generation;
    }

    private EventHandler<int> MakeExitedHandler(int generation)
    {
        EventHandler<int>? handler = null;
        handler = (_, code) =>
        {
            _runService.Exited -= handler;
            OnRunExited(code, generation);
        };
        return handler;
    }

    internal bool LaunchTargetIsCurrent(string projectPath, string configuration)
    {
        if (StartupProject == projectPath && Configuration == configuration) return true;
        StatusMessage = Localizer.Get(StringKeys.StatusLaunchTargetChanged);
        return false;
    }

    [RelayCommand]
    private void StopRun()
    {
        // The generation being stopped, so its exit — which arrives later,
        // asynchronously — is recognised as expected rather than reported as
        // a crash.
        _stoppedRunGeneration = _runGeneration;
        EndHotReload();
        _runService.Stop();
        StopConsoleRun();
        IsRunning = false;
        StatusMessage = Localizer.Get(StringKeys.StatusStopped);
    }

    /// <summary>The process the last build started, for the tests that check the arguments it was given.</summary>
    internal System.Diagnostics.ProcessStartInfo? LastBuildStartInfo => _buildService.LastStartInfo;

    internal void ApplySuccessfulBuild(BuildResult result, string target, string? startupProject)
    {
        var outputs = result.ProjectOutputs
            .Select(output => output with { ProjectPath = PathIdentity.Canonical(output.ProjectPath) })
            .GroupBy(output => output.ProjectPath, PathIdentity.Comparer)
            .Select(project => (
                Launch: SelectProjectOutput(project, result.OutputAssemblyPath),
                Designer: SelectProjectOutput(project, result.OutputAssemblyPath, inProcess: true)))
            .ToArray();

        if (outputs.Length == 0 && startupProject is not null && result.OutputAssemblyPath is { } legacyOutput
            && PathIdentity.Comparer.Equals(result.OutputProjectName, Path.GetFileNameWithoutExtension(startupProject))
            && (PathIdentity.Same(target, startupProject) || IsInFolderOf(legacyOutput, startupProject)))
        {
            var output = new ProjectBuildOutput(PathIdentity.Canonical(startupProject), legacyOutput)
            {
                TargetFramework = ReadFallbackTargetFramework(legacyOutput)
            };
            // The runtime manifest can omit the platform suffix required by dotnet run.
            var designerOutput = output with
            {
                TargetFramework = output.TargetFramework ?? result.OutputRuntimeFramework
            };
            outputs = [(output, designerOutput)];
        }

        var buildId = ++_successfulBuildCount;
        foreach (var (launch, designer) in outputs)
        {
            if (startupProject is not null && PathIdentity.Same(launch.ProjectPath, startupProject))
                _builtOutput = launch;

            if (!CanLoadInShell(designer))
            {
                // Open previews already hold the loaded assembly. A new
                // preview must not reopen that path once its bytes changed.
                if (_projectBuildOutputs.TryGetValue(designer.ProjectPath, out var previous)
                    && previous.Assembly is { } previousAssembly
                    && result.ProjectOutputs.Any(output => PathIdentity.Same(previousAssembly, output.AssemblyPath)))
                    _projectBuildOutputs[designer.ProjectPath] = (previousAssembly, previous.BuildId, false);

                var projectName = Path.GetFileName(launch.ProjectPath);
                var framework = designer.TargetFramework ?? "";
                AppendOutput(IsBuildPlatformSupported(designer)
                    ? Localizer.Get(StringKeys.DesignerBuildRequiresNewerRuntime, projectName, framework)
                    : Localizer.Get(StringKeys.DesignerBuildRequiresAnotherPlatform, projectName, BuildPlatformName(designer)));
                _buildsWithoutDesignerOutput[launch.ProjectPath] = (launch.AssemblyPath, buildId);
                BuildWithoutDesignerOutput?.Invoke(launch.ProjectPath, launch.AssemblyPath, buildId);
                continue;
            }

            _buildsWithoutDesignerOutput.Remove(designer.ProjectPath);
            _projectBuildOutputs[designer.ProjectPath] = (designer.AssemblyPath, buildId, true);
            NotifyProjectBuilt(designer.ProjectPath, designer.AssemblyPath, buildId);
        }
    }

    private static ProjectBuildOutput SelectProjectOutput(
        IEnumerable<ProjectBuildOutput> outputs, string? reportedAssembly, bool inProcess = false)
    {
        // Build output can list a foreign RID last. A local or portable build
        // is usable by the launcher and designer on this machine.
        var localOutputs = outputs.Where(IsLocalRuntime).ToArray();
        var candidates = localOutputs.Length > 0 ? localOutputs : outputs;
        if (inProcess)
        {
            // A launched app has its own runtime, while the designer loads
            // controls into the shell and must use its framework version.
            var supported = candidates.Where(CanLoadInShell).ToArray();
            if (supported.Length > 0) candidates = supported;
        }

        return candidates.FirstOrDefault(output => output.AssemblyPath == reportedAssembly)
            ?? candidates.FirstOrDefault(output => output.TargetFramework == "net11.0"
                || Path.GetFileName(Path.GetDirectoryName(output.AssemblyPath)) == "net11.0")
            ?? candidates.First();
    }

    private static bool IsLocalRuntime(ProjectBuildOutput output) =>
        string.IsNullOrEmpty(output.RuntimeIdentifier)
        || output.RuntimeIdentifier.Equals(RuntimeInformation.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase);

    private static bool IsBuildPlatformSupported(ProjectBuildOutput output) =>
        IsLocalRuntime(output) && IsBuildFrameworkSupported(output);

    internal string? CurrentBuildPlatformFailure =>
        _builtOutput is { } output && !IsRunPlatformSupported(output)
            ? Localizer.Get(StringKeys.StatusStartFailed,
                Localizer.Get(StringKeys.StatusBuildRequiresAnotherPlatform, BuildPlatformName(output)))
            : null;

    private static bool IsRunPlatformSupported(ProjectBuildOutput output)
    {
        if (!IsBuildFrameworkSupported(output)) return false;
        if (output.RuntimeIdentifier is not { Length: > 0 } runtime) return true;

        // A separate process can use an architecture the operating system emulates.
        return RuntimePlatform(runtime).Equals(RuntimePlatform(RuntimeInformation.RuntimeIdentifier),
            StringComparison.OrdinalIgnoreCase);

        static string RuntimePlatform(string identifier)
        {
            var separator = identifier.LastIndexOf('-');
            return separator < 0 ? identifier : identifier[..separator];
        }
    }

    private static bool IsBuildFrameworkSupported(ProjectBuildOutput output) =>
        OperatingSystem.IsWindows()
        || output.TargetFramework?.Contains("-windows", StringComparison.OrdinalIgnoreCase) != true;

    private static string? BuildPlatformName(ProjectBuildOutput output) =>
        IsLocalRuntime(output) ? output.TargetFramework : output.RuntimeIdentifier;

    private static bool CanLoadInShell(ProjectBuildOutput output)
    {
        if (!IsBuildPlatformSupported(output)) return false;

        var framework = output.TargetFramework;
        if (framework is null || !framework.StartsWith("net", StringComparison.OrdinalIgnoreCase))
            return true;

        var separator = framework.IndexOf('.');
        return separator <= 3
            || !int.TryParse(framework.AsSpan(3, separator - 3), out var major)
            || major <= Environment.Version.Major;
    }

    private static string? ReadFallbackTargetFramework(string assemblyPath)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(assemblyPath));
        if (string.IsNullOrEmpty(folder)) return null;

        var framework = System.Text.RegularExpressions.Regex.Match(folder,
            @"^net[0-9]+\.[0-9]+(?:-windows[0-9.]*)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return framework.Success ? framework.Value : null;
    }

    private static bool IsInFolderOf(string file, string project) =>
        Path.GetFullPath(file).StartsWith(
            Path.GetDirectoryName(Path.GetFullPath(project)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The startup project's name for a menu label, or the word "Project" when none is chosen.</summary>
    internal string StartupProjectNameForMenu =>
        (StartupProject is null ? null : Path.GetFileNameWithoutExtension(StartupProject))
        ?? Localizer.Get(StringKeys.MenuBuildProjectFallback);

    /// <summary>
    /// Brings what depends on the solution's projects up to date once a project's properties are saved.
    /// </summary>
    /// <remarks>
    /// The language service reads the project again, so a changed RootNamespace, Option Strict or Imports
    /// reaches the diagnostics of the open files without reopening the solution; those files are then checked
    /// again. The projects offered to run are read again too, so a project made an executable can be started.
    /// Before this, the Problems panel kept the answers of the old properties until the solution was reopened.
    /// </remarks>
    public async Task ProjectPropertiesSavedAsync()
    {
        if (SolutionPath is not { Length: > 0 } solution) return;

        await ReloadLanguageServiceAsync().ConfigureAwait(true);
        await RefreshRunnableProjectsAsync(solution).ConfigureAwait(true);
        await RefreshDiagnosticsOfAsync(OpenDocuments.ToList()).ConfigureAwait(true);
    }

    /// <summary>
    /// Reads the runnable projects and the startup project again, as opening the solution did.
    /// </summary>
    /// <remarks>
    /// The startup project the user chose stays while it still runs. Otherwise the one the solution starts is
    /// chosen, which is how a solution with a single executable behaves when it is opened.
    /// </remarks>
    private async Task RefreshRunnableProjectsAsync(string solution)
    {
        var catalog = await Task.Run(() => ProjectCatalog.Read(solution)).ConfigureAwait(true);

        RunnableProjects = catalog.Runnable;
        OnPropertyChanged(nameof(RunnableProjects));

        if (StartupProject is null || !RunnableProjects.Contains(StartupProject, StringComparer.Ordinal))
            StartupProject = catalog.Startup;

        OnPropertyChanged(nameof(StartupProject));
    }
}
