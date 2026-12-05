using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// Getting from a project to something that can be run or debugged.
///
/// "The build produced no assembly" was said for three different reasons — no
/// project, a build that failed, a build that produced nothing — and only one
/// of them is about an assembly. It also only ever looked in bin/Debug, so
/// choosing Release found the Debug output or nothing at all.
/// </summary>
public sealed class BuildAndRunTests : IDisposable
{
    private readonly string _root =
        Directory.CreateTempSubdirectory("basalt-buildrun-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string WriteProject(string body = "", string name = "Probe")
    {
        var path = Path.Combine(_root, $"{name}.vbproj");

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
            body.Length > 0
                ? body
                : "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");

        return path;
    }

    [AvaloniaFact]
    public void ProcessExitReplacesTheRunningStatusWithTheExitCode()
    {
        using var viewModel = new MainWindowViewModel();
        viewModel.SetRunningForTests(true);
        viewModel.StatusMessage = "Running";
        viewModel.ReportRunExitedForTests(7);
        Assert.False(viewModel.IsRunning);
        Assert.Equal(Basalt.Core.Localization.Localizer.Get("Status_RunExited", 7), viewModel.StatusMessage);
    }

    [AvaloniaFact]
    public void StopRunKeepsTheStoppedStatusWhenTheKilledProcessExitArrivesLate()
    {
        using var viewModel = new MainWindowViewModel();
        var generation = viewModel.StartRunGenerationForTests();

        viewModel.StopRunCommand.Execute(null);
        Assert.Equal(Basalt.Core.Localization.Localizer.Get(Basalt.Core.Localization.StringKeys.StatusStopped),
            viewModel.StatusMessage);

        // Process.Exited is asynchronous: the kill Stop asked for can still
        // report in after the status bar already says "stopped".
        viewModel.ReportRunExitedForTests(137, generation);

        Assert.Equal(Basalt.Core.Localization.Localizer.Get(Basalt.Core.Localization.StringKeys.StatusStopped),
            viewModel.StatusMessage);
        Assert.False(viewModel.IsRunning);
    }

    [AvaloniaFact]
    public void LateExitFromAPreviousRunDoesNotOverwriteTheCurrentStatus()
    {
        using var viewModel = new MainWindowViewModel();
        var previousGeneration = viewModel.StartRunGenerationForTests();

        // A newer run is already the one anybody cares about.
        viewModel.StartRunGenerationForTests();
        viewModel.StatusMessage = "Building the next run";

        viewModel.ReportRunExitedForTests(99, previousGeneration);

        Assert.Equal("Building the next run", viewModel.StatusMessage);
        Assert.True(viewModel.IsRunning);
    }

    [AvaloniaFact]
    public async Task RunWhileAlreadyRunningReportsStatusAlreadyRunning()
    {
        var marker = Path.Combine(_root, "already-running.txt");
        var project = WriteProject("""
            Module Program
                Sub Main()
                    System.IO.File.WriteAllText("already-running.txt", "started")
                    System.Threading.Thread.Sleep(5000)
                End Sub
            End Module
            """);
        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(project);

        await viewModel.RunCommand.ExecuteAsync(null);
        for (var attempt = 0; attempt < 100 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Assert.True(File.Exists(marker));

        // The first run is still going: asking to run again must say so
        // rather than silently doing nothing or starting a second process,
        // and must say so before building: a build would clear the Problems
        // list (and on Windows fail on the locked output).
        viewModel.Diagnostics.Add(new Basalt.Core.Model.IdeDiagnostic(
            "X1", "stale", Basalt.Core.Model.DiagnosticSeverity.Warning, "Program.vb", 1, 1));
        viewModel.BuildOutput.Add("kept");
        await viewModel.RunCommand.ExecuteAsync(null);
        Assert.Contains(viewModel.Diagnostics, d => d.Message == "stale");
        Assert.Contains("kept", viewModel.BuildOutput);

        Assert.Equal(Basalt.Core.Localization.Localizer.Get(Basalt.Core.Localization.StringKeys.StatusAlreadyRunning),
            viewModel.StatusMessage);

        viewModel.StopRunCommand.Execute(null);
    }

    [AvaloniaFact]
    public async Task AProjectThatBuildsGivesAnAssembly()
    {
        var vm = new MainWindowViewModel();

        await vm.OpenSolutionAsync(WriteProject());

        var assembly = await vm.BuildForDebuggingAsync();

        Assert.NotNull(assembly);
        Assert.True(File.Exists(assembly));
    }

    [AvaloniaFact]
    public async Task ChoosingReleaseLooksInTheReleaseFolder()
    {
        var vm = new MainWindowViewModel();

        await vm.OpenSolutionAsync(WriteProject());

        vm.Configuration = "Release";

        var assembly = await vm.BuildForDebuggingAsync();

        Assert.NotNull(assembly);
        Assert.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            assembly, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ABuildThatFailsGivesNothingAndSaysWhy()
    {
        var vm = new MainWindowViewModel();

        await vm.OpenSolutionAsync(WriteProject(
            "Module Program\n    Sub Main()\n        NoSuchMethod()\n    End Sub\nEnd Module\n"));

        var assembly = await vm.BuildForDebuggingAsync();

        Assert.Null(assembly);

        // The reason is in the problems, not swallowed.
        Assert.Contains(vm.Diagnostics,
            d => d.Severity == Basalt.Core.Model.DiagnosticSeverity.Error);
    }

    [AvaloniaFact]
    public async Task ItFindsAnAssemblyNamedDifferentlyFromItsProject()
    {
        // AssemblyName need not match the project file, and looking only for
        // "{project}.dll" then found nothing at all.
        var path = Path.Combine(_root, "Probe.vbproj");

        await File.WriteAllTextAsync(path, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
                <AssemblyName>SomethingElse</AssemblyName>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(_root, "Program.vb"),
            "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");

        var vm = new MainWindowViewModel();

        await vm.OpenSolutionAsync(path);

        var assembly = await vm.BuildForDebuggingAsync();

        Assert.NotNull(assembly);
        Assert.EndsWith("SomethingElse.dll", assembly, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task RenamingTheAssemblyDoesNotDebugThePreviousOutput()
    {
        var path = Path.Combine(_root, "Probe.vbproj");
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """;
        await File.WriteAllTextAsync(path, project);
        await File.WriteAllTextAsync(Path.Combine(_root, "Program.vb"),
            "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");
        var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(path);
        var original = await viewModel.BuildForDebuggingAsync();
        Assert.NotNull(original);
        Assert.EndsWith("Probe.dll", original, StringComparison.Ordinal);

        // Keep a previous output as a custom build target or interrupted cleanup can.
        File.Copy(original, Path.Combine(_root, "Stale.dll"));
        var renamedProject = project.Replace("</PropertyGroup>",
            "<AssemblyName>Renamed</AssemblyName></PropertyGroup>", StringComparison.Ordinal)
            .Replace("</Project>", """
                <Target Name="RetainPreviousAssembly" AfterTargets="Build">
                  <Copy SourceFiles="$(MSBuildProjectDirectory)/Stale.dll" DestinationFiles="$(TargetDir)Probe.dll" />
                </Target>
                </Project>
                """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, renamedProject);
        var renamed = await viewModel.BuildForDebuggingAsync();
        Assert.True(File.Exists(original));
        Assert.NotNull(renamed);
        Assert.EndsWith("Renamed.dll", renamed, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task WithNoProjectItSaysSo()
    {
        var vm = new MainWindowViewModel();

        Assert.Null(await vm.BuildForDebuggingAsync());
        Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
    }

    [AvaloniaFact]
    public async Task RunCommandLaunchesTheBuiltApplication()
    {
        var marker = Path.Combine(_root, "started.txt");
        var project = WriteProject("Module Program\n    Sub Main()\n        System.IO.File.WriteAllText(\"started.txt\", \"started\")\n    End Sub\nEnd Module\n");
        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(project);
        await vm.RunCommand.ExecuteAsync(null);
        for (var attempt = 0; attempt < 100 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, vm.BuildOutput));
        Assert.Equal("started", await File.ReadAllTextAsync(marker));
        // Play runs the project through "dotnet run --no-build": that keeps
        // launchSettings.json (environment, arguments, URLs) and does not
        // compile a second time after the build Play just did.
        var arguments = vm.LastLaunchArgumentsForTests.ToList();
        Assert.Equal("run", arguments[0]);
        Assert.Equal(project, arguments[arguments.IndexOf("--project") + 1]);
        Assert.Contains("--no-build", arguments);
    }

    [AvaloniaTheory]
    [InlineData(false, "Probe")]
    [InlineData(true, "custom")]
    public async Task RunAppliesALegacyVisualBasicProfileWithoutMovingIt(bool overridesProfileName, string expectedProfileName)
    {
        var project = WriteProject("""
            Module Program
                Sub Main(arguments As String())
                    Dim profile = System.Environment.GetEnvironmentVariable("BASALT_TEST_LAUNCH")
                    Dim profileName = System.Environment.GetEnvironmentVariable("DOTNET_LAUNCH_PROFILE")
                    Dim urls = System.Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
                    System.IO.File.WriteAllText("starting.txt", String.Join("|", profile, profileName, urls, String.Join("|", arguments)))
                    System.IO.File.Move("starting.txt", "started.txt")
                End Sub
            End Module
            """);
        var projectSource = await File.ReadAllTextAsync(project);
        var runtime = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        if (overridesProfileName)
            projectSource = projectSource.Replace("</PropertyGroup>", $"""
                <RuntimeIdentifier>{runtime}</RuntimeIdentifier>
                <SelfContained>false</SelfContained>
                <UseAppHost>false</UseAppHost>
                </PropertyGroup>
                """, StringComparison.Ordinal);

        await File.WriteAllTextAsync(project, projectSource.Replace("</Project>", """
            <Target Name="VerifyLaunchEnvironmentIsolation" BeforeTargets="ComputeRunArguments">
              <Error Condition="'$(BASALT_TEST_LAUNCH)' != ''" Text="The launch profile was inherited by MSBuild." />
            </Target>
            <Target Name="AddProjectRunArgument" AfterTargets="ComputeRunArguments">
              <PropertyGroup>
                <RunArguments>$(RunArguments) "from MSBuild"</RunArguments>
              </PropertyGroup>
              <Warning Text="Launch query fixture {argument}." />
            </Target>
            </Project>
            """, StringComparison.Ordinal));
        var workingDirectory = Directory.CreateDirectory(Path.Combine(_root, "Work Folder")).FullName;
        var legacyDirectory = Directory.CreateDirectory(Path.Combine(_root, "Properties")).FullName;
        var legacyProfile = Path.Combine(legacyDirectory, "launchSettings.json");
        var profileNameOverride = overridesProfileName ? """, "DOTNET_LAUNCH_PROFILE": "custom" """ : "";
        var profile = $$"""
            {
                "profiles": {
                    "IIS": { "commandName": "IISExpress" },
                    "Probe": {
                        "commandName": "Project",
                        "workingDirectory": "Work Folder",
                        "commandLineArgs": "\"two words\"",
                        "applicationUrl": "http://localhost:7001",
                        "environmentVariables": { "BASALT_TEST_LAUNCH": "legacy"{{profileNameOverride}} }
                    }
                }
            }
            """;
        await File.WriteAllTextAsync(legacyProfile, profile);

        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(project);
        await vm.RunCommand.ExecuteAsync(null);

        Assert.True(File.Exists(legacyProfile));
        Assert.Equal(profile, await File.ReadAllTextAsync(legacyProfile));
        Assert.False(File.Exists(Path.Combine(_root, "My Project", "launchSettings.json")));
        var marker = Path.Combine(workingDirectory, "started.txt");
        for (var attempt = 0; attempt < 100 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, vm.BuildOutput));
        Assert.Equal($"legacy|{expectedProfileName}|http://localhost:7001|from MSBuild|two words",
            await File.ReadAllTextAsync(marker));
        if (overridesProfileName)
            Assert.Contains(vm.LastLaunchArgumentsForTests, argument =>
                argument.EndsWith(Path.Combine(runtime, "Probe.dll"), StringComparison.Ordinal));
    }

#if NET11_0_OR_GREATER
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RunUsesTheFrameworkOfTheSelectedBuildOutput(bool legacyProfile, bool runtimeVariants)
    {
        var marker = Path.Combine(_root, "started.txt");
        var project = WriteProject("""
            Module Program
                Sub Main()
                    Dim path = System.Reflection.Assembly.GetExecutingAssembly().Location
                    System.IO.File.WriteAllText("starting.txt", path)
                    System.IO.File.Move("starting.txt", "started.txt")
                End Sub
            End Module
            """);
        var source = await File.ReadAllTextAsync(project);
        source = source.Replace("<TargetFramework>net10.0</TargetFramework>", """
            <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
            <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
            <OutputPath>bin/$(Configuration)/variant-$(TargetFramework)</OutputPath>
            """, StringComparison.Ordinal);
        var hostRuntime = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        if (runtimeVariants)
        {
            var foreignRuntime = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
            source = source.Replace("</PropertyGroup>", $"""
                <RuntimeIdentifier Condition="'$(TargetFramework)' == 'net10.0'">{hostRuntime}</RuntimeIdentifier>
                <RuntimeIdentifier Condition="'$(TargetFramework)' == 'net11.0'">{foreignRuntime}</RuntimeIdentifier>
                <SelfContained>false</SelfContained>
                <UseAppHost>false</UseAppHost>
                </PropertyGroup>
                """, StringComparison.Ordinal);
        }

        await File.WriteAllTextAsync(project, source);
        if (legacyProfile)
        {
            Directory.CreateDirectory(Path.Combine(_root, "Properties"));
            await File.WriteAllTextAsync(Path.Combine(_root, "Properties", "launchSettings.json"),
                """{"profiles":{"Probe":{"commandName":"Project"}}}""");
        }

        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(project);
        string? builtAssembly = null;
        using var subscription = vm.SubscribeToSuccessfulBuilds((owner, assembly, _) =>
        {
            if (PathIdentity.Same(owner, project))
                builtAssembly = assembly;
        });
        await vm.RunCommand.ExecuteAsync(null);

        for (var attempt = 0; attempt < 160 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }

        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, vm.BuildOutput));
        var runningAssembly = await File.ReadAllTextAsync(marker);
        Assert.NotNull(builtAssembly);
        Assert.True(PathIdentity.Same(builtAssembly, runningAssembly), $"Expected {builtAssembly}, ran {runningAssembly}.");
        Assert.Contains("variant-net", runningAssembly);
        if (runtimeVariants)
            Assert.EndsWith(Path.Combine("variant-net10.0", hostRuntime, "Probe.dll"), runningAssembly, StringComparison.Ordinal);
    }
#endif

    [AvaloniaTheory]
    [InlineData("Probe", true)]
    [InlineData("NestedLibrary", false)]
    public void TextOutputIsAssignedOnlyWhenTheProjectLabelMatches(string projectLabel, bool matches)
    {
        var startup = WriteProject();
        var solution = Path.Combine(_root, "Example.slnx");
        var assembly = Path.Combine(_root, "bin", "CustomAssemblyName.dll");
        using var vm = new MainWindowViewModel();
        var outputs = new List<string>();
        using var subscription = vm.SubscribeToSuccessfulBuilds((_, output, _) => outputs.Add(output));

        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            OutputProjectName = projectLabel
        }, solution, startup);

        if (matches)
            Assert.Equal(assembly, Assert.Single(outputs));
        else
            Assert.Empty(outputs);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TextOutputFromANewerFrameworkIsNotLoadedIntoTheDesigner(bool standardDirectory)
    {
        var project = WriteProject();
        var framework = $"net{Environment.Version.Major + 1}.0";
        var outputDirectory = standardDirectory ? framework : "custom";
        var assembly = Path.Combine(_root, "bin", "Debug", outputDirectory, "Probe.dll");
        using var vm = new MainWindowViewModel();
        var previews = new List<string?>();
        using var subscription = vm.SubscribeToProjectOutputs((_, output, _) => previews.Add(output));

        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            OutputProjectName = "Probe",
            OutputRuntimeFramework = standardDirectory ? null : framework
        }, project, project);

        Assert.Empty(previews);
        Assert.Contains(Localizer.Get(StringKeys.DesignerBuildRequiresNewerRuntime,
            Path.GetFileName(project), framework), vm.BuildOutput);
    }

    [AvaloniaFact]
    public void BuildSelectionPrefersTheLocalRuntimeOverAForeignReportedOutput()
    {
        var project = WriteProject();
        var foreign = Path.Combine(_root, "foreign", "Probe.dll");
        var local = Path.Combine(_root, "local", "Probe.dll");
        var foreignRuntime = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        var result = new BuildResult(true, [], foreign, TimeSpan.Zero)
        {
            ProjectOutputs =
            [
                new(project, foreign) { TargetFramework = "net11.0", RuntimeIdentifier = foreignRuntime },
                new(project, local) { TargetFramework = "net10.0", RuntimeIdentifier = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier }
            ]
        };
        var published = new List<string>();
        using var vm = new MainWindowViewModel();
        using var subscription = vm.SubscribeToSuccessfulBuilds((_, output, _) => published.Add(output));

        vm.ApplySuccessfulBuild(result, project, project);

        Assert.Equal(local, Assert.Single(published));
    }

    [AvaloniaFact]
    public async Task DebugBuildReportsTheForeignRuntimeInsteadOfReturningAnAssembly()
    {
        var project = WriteProject();
        var foreignRid = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        var markup = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, markup.Replace("</PropertyGroup>", $"""
              <RuntimeIdentifier>{foreignRid}</RuntimeIdentifier>
              <UseAppHost>false</UseAppHost>
              <SelfContained>false</SelfContained>
            </PropertyGroup>
            """, StringComparison.Ordinal));

        using var host = new TestWindow();
        var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await vm.OpenSolutionAsync(project);
        var assembly = await vm.BuildForDebuggingAsync();

        Assert.Null(assembly);
        Assert.Contains(foreignRid, vm.StatusMessage);
        Assert.Contains(Directory.EnumerateFiles(_root, "Probe.dll", SearchOption.AllDirectories),
            path => path.Contains(foreignRid, StringComparison.Ordinal));

        var start = typeof(Basalt.Shell.MainWindow).GetMethod("StartOrContinueDebuggingAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await Assert.IsAssignableFrom<Task>(start.Invoke(host.Window, [null]));

        Assert.Contains($"[debug] {vm.StatusMessage}", vm.BuildOutput);
        Assert.DoesNotContain($"[debug] {Localizer.Get(StringKeys.DebugNoAssembly, Path.GetFileName(project))}",
            vm.BuildOutput);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunReportsAnotherPlatformBeforeStartingATerminal(bool foreignRuntime)
    {
        if (!foreignRuntime && OperatingSystem.IsWindows())
            Assert.Skip("Windows desktop output is compatible with a Windows shell.");

        var project = WriteProject();
        var assembly = Path.Combine(_root, "Probe.dll");
        await File.WriteAllTextAsync(assembly, "");
        var foreignRid = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        const string windowsFramework = "net10.0-windows10.0.19041.0";
        using var vm = new MainWindowViewModel { StartupProject = project };
        var terminalRequested = false;
        vm.RunInTerminal = (_, _, _, _, _) =>
        {
            terminalRequested = true;
            throw new InvalidOperationException("The terminal should not be requested.");
        };
        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            ProjectOutputs =
            [
                new(project, assembly)
                {
                    TargetFramework = foreignRuntime ? "net10.0" : windowsFramework,
                    RuntimeIdentifier = foreignRuntime ? foreignRid : null
                }
            ]
        }, project, project);

        await vm.RunBuiltProjectAsync();

        Assert.False(terminalRequested);
        Assert.Contains(foreignRuntime ? foreignRid : windowsFramework, vm.StatusMessage);
    }

    [AvaloniaFact]
    public void DesignerReceivesTheAssemblyCompatibleWithTheShellRuntime()
    {
        var project = WriteProject();
        var hostCompatible = Path.Combine(_root, "current", "Probe.dll");
        var newer = Path.Combine(_root, "newer", "Probe.dll");
        var hostMajor = Environment.Version.Major;
        var result = new BuildResult(true, [], newer, TimeSpan.Zero)
        {
            ProjectOutputs =
            [
                new(project, newer) { TargetFramework = $"net{hostMajor + 1}.0" },
                new(project, hostCompatible) { TargetFramework = $"net{hostMajor}.0" }
            ]
        };
        var published = new List<string>();
        using var vm = new MainWindowViewModel();
        using var subscription = vm.SubscribeToSuccessfulBuilds((_, output, _) => published.Add(output));

        vm.ApplySuccessfulBuild(result, project, project);

        Assert.Equal(hostCompatible, Assert.Single(published));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void DesignerIgnoresOutputsForAnotherPlatform(bool foreignRuntime)
    {
        if (!foreignRuntime && OperatingSystem.IsWindows())
            Assert.Skip("Windows desktop output is compatible with a Windows shell.");

        var project = WriteProject();
        var assembly = Path.Combine(_root, "foreign", "Probe.dll");
        var framework = $"net{Environment.Version.Major}.0";
        var foreignRid = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        var output = new ProjectBuildOutput(project, assembly)
        {
            TargetFramework = foreignRuntime ? framework : framework + "-windows10.0.19041.0",
            RuntimeIdentifier = foreignRuntime ? foreignRid : null
        };
        using var vm = new MainWindowViewModel();
        var previewOutputs = new List<string?>();
        using var subscription = vm.SubscribeToProjectOutputs((_, path, _) => previewOutputs.Add(path));

        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            ProjectOutputs = [output]
        }, project, project);

        Assert.Empty(previewOutputs);
        Assert.Contains(Localizer.Get(StringKeys.DesignerBuildRequiresAnotherPlatform, Path.GetFileName(project),
            output.RuntimeIdentifier ?? output.TargetFramework!), vm.BuildOutput);
    }

    [AvaloniaFact]
    public void NewerOnlyBuildKeepsTheLastUsableDesignerOutput()
    {
        var project = WriteProject();
        var current = Path.Combine(_root, "current", "Probe.dll");
        var newer = Path.Combine(_root, "newer", "Probe.dll");
        var hostMajor = Environment.Version.Major;
        using var vm = new MainWindowViewModel();
        var previewOutputs = new List<string?>();
        var successfulBuilds = new List<string>();
        using var preview = vm.SubscribeToProjectOutputs((_, output, _) => previewOutputs.Add(output));
        using var successful = vm.SubscribeToSuccessfulBuilds((_, output, _) => successfulBuilds.Add(output));

        vm.ApplySuccessfulBuild(new BuildResult(true, [], current, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, current) { TargetFramework = $"net{hostMajor}.0" }]
        }, project, project);
        vm.ApplySuccessfulBuild(new BuildResult(true, [], newer, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, newer) { TargetFramework = $"net{hostMajor + 1}.0" }]
        }, project, project);

        Assert.Equal(current, Assert.Single(previewOutputs));
        Assert.Equal([current, newer], successfulBuilds);
        Assert.Contains(Localizer.Get(StringKeys.DesignerBuildRequiresNewerRuntime,
            Path.GetFileName(project), $"net{hostMajor + 1}.0"), vm.BuildOutput);
        using var replay = vm.SubscribeToProjectOutputs((_, output, _) => previewOutputs.Add(output));
        Assert.Equal([current, current], previewOutputs);
        using var replaySuccess = vm.SubscribeToSuccessfulBuilds((_, output, _) => successfulBuilds.Add(output));
        Assert.Equal([current, newer, newer], successfulBuilds);
    }

    [AvaloniaFact]
    public void NewerBuildAtTheSamePathIsNotReplayedToAReopenedDesigner()
    {
        var project = WriteProject();
        var assembly = Path.Combine(_root, "shared-output", "Probe.dll");
        var hostMajor = Environment.Version.Major;
        using var vm = new MainWindowViewModel();
        var activePreview = new List<string?>();
        using var active = vm.SubscribeToProjectOutputs((_, output, _) => activePreview.Add(output));

        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, assembly) { TargetFramework = $"net{hostMajor}.0" }]
        }, project, project);
        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, assembly) { TargetFramework = $"net{hostMajor + 1}.0" }]
        }, project, project);

        Assert.Equal(assembly, Assert.Single(activePreview));
        var newPreview = new List<string?>();
        using var replay = vm.SubscribeToProjectOutputs((_, output, _) => newPreview.Add(output));
        Assert.Empty(newPreview);

        vm.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, assembly) { TargetFramework = $"net{hostMajor}.0" }]
        }, project, project);

        Assert.Equal(assembly, Assert.Single(newPreview));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunUsesTheProjectConfigurationMappedByTheSolution(bool explicitPlatform)
    {
        var marker = Path.Combine(_root, "started.txt");
        var project = WriteProject("""
            Module Program
                Sub Main()
                    System.IO.File.WriteAllText("started.txt", "mapped")
                End Sub
            End Module
            """);
        var solution = Path.Combine(_root, "Mapped.slnx");
        var platformDeclaration = explicitPlatform
            ? """<Configurations><Platform Name="x64" /></Configurations>"""
            : "";
        var mappingPlatform = explicitPlatform ? "x64" : "Any CPU";
        await File.WriteAllTextAsync(solution, $$"""
            <Solution>
              {{platformDeclaration}}
              <Project Path="{{Path.GetFileName(project)}}">
                <BuildType Solution="Debug|{{mappingPlatform}}" Project="Release" />
                <Platform Solution="Debug|{{mappingPlatform}}" Project="Any CPU" />
              </Project>
            </Solution>
            """);

        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(solution);
        Assert.Equal("Debug", vm.Configuration);
        Assert.Equal(explicitPlatform ? "x64" : null, vm.BuildPlatform);
        await vm.RunCommand.ExecuteAsync(null);

        var arguments = vm.LastLaunchArgumentsForTests.ToList();
        Assert.Contains("Release", arguments);
        Assert.Contains("-p:Platform=AnyCPU", arguments);
        for (var attempt = 0; attempt < 100 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }

        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, vm.BuildOutput));
        Assert.Equal("mapped", await File.ReadAllTextAsync(marker));
    }

    [AvaloniaFact]
    public async Task PlayButtonStartsTheApplicationWithOrWithoutAnInstalledDebugger()
    {
        var marker = Path.Combine(_root, "play-started.txt");
        var project = WriteProject("Module Program\n    Sub Main()\n        System.IO.File.WriteAllText(\"play-started.txt\", \"started\")\n    End Sub\nEnd Module\n");
        using var host = new TestWindow();
        var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await vm.OpenSolutionAsync(project);
        var start = typeof(Basalt.Shell.MainWindow).GetMethod("StartOrContinueDebuggingAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await Assert.IsAssignableFrom<Task>(start.Invoke(host.Window, [null]));
        for (var attempt = 0; attempt < 150 && !File.Exists(marker); attempt++)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, vm.BuildOutput));
    }

    [AvaloniaFact]
    public async Task SaveFailureIsReportedAndDoesNotStartDebugging()
    {
        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(WriteProject());
        var directory = Path.Combine(_root, "not-a-document.vb");
        Directory.CreateDirectory(directory);
        var document = new EditorDocumentViewModel(directory, "before");
        document.Text = "after";
        vm.OpenDocuments.Add(document);
        Assert.Null(await vm.BuildForDebuggingAsync());
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsRunning);
        Assert.Contains("interrupted", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingLaunchTargetDuringBuildDoesNotUseAnotherOutput(bool changeConfiguration)
    {
        var first = WriteProject(name: "First");
        var second = WriteProject(name: "Second");
        using var vm = new MainWindowViewModel();
        await vm.OpenSolutionAsync(second);
        Assert.NotNull(await vm.BuildForDebuggingAsync());
        vm.SetStartupProject(first);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(MainWindowViewModel.IsBusy) || !vm.IsBusy) return;
            if (changeConfiguration) vm.Configuration = "Release";
            else vm.SetStartupProject(second);
        };
        Assert.Null(await vm.BuildForDebuggingAsync());
        Assert.False(File.Exists(Path.Combine(_root, "bin", "Debug", "net10.0", "First.dll")));
        Assert.False(vm.IsRunning);
        Assert.Contains("changed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }
}
