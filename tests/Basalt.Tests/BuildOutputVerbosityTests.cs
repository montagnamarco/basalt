using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// What a build writes to the Output panel: what Visual Studio shows, the
/// errors, the assembly produced and the outcome, not MSBuild's working notes.
/// </summary>
/// <remarks>
/// The build ran with "-v normal", and Ctrl+F5 on a one-file program filled the
/// Output panel with the compiler's full command line (hundreds of reference
/// paths) and the compiler server's pipe messages, burying "hello" under them.
/// Reintroduced once ("-v normal"): the first assertion failed.
/// </remarks>
public sealed class BuildOutputVerbosityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-verbosity-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string WriteProject(string source, string? directory = null, string targetFramework = "net10.0")
    {
        directory ??= _root;
        var project = Path.Combine(directory, "Quiet.vbproj");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{targetFramework}</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "Program.vb"), source);
        return project;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task BuildKeepsItsExitCodeAndDrainsOutputWhenAWorkerKeepsThePipeOpen(int exitCode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The pipe fixture uses a Unix shell.");
            return;
        }

        var project = WriteProject("");
        var executable = Path.Combine(_root, "stuck-build");
        var severity = exitCode == 0 ? "warning" : "error";
        await File.WriteAllTextAsync(executable, $"""
            #!/bin/sh
            (/bin/sleep 1; printf '%s\n' '{severity} MSB9998: Delayed worker output.' >&2; exec /bin/sleep 14) &
            exit {exitCode}
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var service = new MsBuildBuildService { DotnetExecutableForTests = executable };
        var incompleteOutputReported = false;
        service.OutputReceived += (_, line) =>
        {
            if (line == Localizer.Get(StringKeys.BuildOutputIncomplete))
                incompleteOutputReported = true;
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await service.BuildAsync(project, ct: deadline.Token);

        Assert.Equal(exitCode == 0, result.Succeeded);
        var expectedSeverity = exitCode == 0 ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error;
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "MSB9998"
            && diagnostic.Severity == expectedSeverity);
        Assert.Null(result.OutputAssemblyPath);
        Assert.True(incompleteOutputReported);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public async Task ACorruptBinaryLogPreservesTheOutcomeAndKeepsOnlySuccessfulOutputs(
        bool withRuntimeConfig, int exitCode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The binary log fixture uses a Unix shell.");
            return;
        }

        var project = WriteProject("");
        var expectedAssembly = Path.Combine(_root, "Quiet.dll");
        File.Copy(typeof(BuildOutputVerbosityTests).Assembly.Location, expectedAssembly);
        if (withRuntimeConfig)
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(expectedAssembly, ".runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0"}}""");
        }
        var executable = Path.Combine(_root, "corrupt-binlog");
        await File.WriteAllTextAsync(executable, $$"""
            #!/bin/sh
            for argument do
              case "$argument" in
                -bl:*)
                  log=${argument#-bl:}
                  printf '%s' 'not a binary log' >"${log%%;*}"
                  ;;
              esac
            done
            printf 'Quiet -> %s/Quiet.dll\n' "$PWD"
            if [ {{exitCode}} -ne 0 ]; then
              printf '%s\n' 'error MSB9998: The build failed after printing an assembly path.' >&2
            fi
            exit {{exitCode}}
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var service = new MsBuildBuildService { DotnetExecutableForTests = executable };
        var reportedOutput = new System.Collections.Concurrent.ConcurrentQueue<string>();
        service.OutputReceived += (_, line) => reportedOutput.Enqueue(line);

        var result = await service.BuildAsync(project);

        Assert.Equal(exitCode == 0, result.Succeeded);
        Assert.Empty(result.ProjectOutputs);
        if (exitCode != 0)
        {
            Assert.Null(result.OutputAssemblyPath);
            Assert.Null(result.OutputProjectName);
            Assert.Null(result.OutputRuntimeFramework);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "MSB9998"
                && diagnostic.Severity == DiagnosticSeverity.Error);
            return;
        }

        Assert.Equal(expectedAssembly, result.OutputAssemblyPath);
        Assert.Equal("Quiet", result.OutputProjectName);
        var expectedFramework = withRuntimeConfig ? "net11.0" : $"net{Environment.Version.Major}.0";
        Assert.Equal(expectedFramework, result.OutputRuntimeFramework);
        Assert.Contains(Localizer.Get(StringKeys.BuildBinaryLogIncomplete), reportedOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATruncatedSdk11BinaryLogPreservesTheBuildOutcome(bool succeeds)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The truncation fixture uses a Unix shell.");
        await SdkBuildFixture.PinAsync(_root);
        var project = WriteProject("""
            Module Program
                Sub Main()
                End Sub
            End Module
            """, targetFramework: "net11.0");
        var service = new MsBuildBuildService();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var original = await service.BuildAsync(project, ct: deadline.Token);
        Assert.True(original.Succeeded);
        var originalOutput = Assert.Single(original.ProjectOutputs);
        Assert.Equal("net11.0", originalOutput.TargetFramework);

        if (!succeeds)
            await File.WriteAllTextAsync(Path.Combine(_root, "Program.vb"), """
                Module Program
                    Sub Main()
                        MissingMethod()
                    End Sub
                End Module
                """);

        var executable = Path.Combine(_root, "truncate-binlog");
        await File.WriteAllTextAsync(executable, """
            #!/bin/sh
            dotnet "$@"
            build_status=$?
            for argument do
              case "$argument" in
                -bl:*)
                  log=${argument#-bl:}
                  log=${log%%;*}
                  [ "$(/usr/bin/wc -c <"$log")" -gt 1024 ] || exit 99
                  /bin/mv "$log" "$log.complete" || exit 1
                  /usr/bin/head -c 1024 "$log.complete" >"$log" || exit 1
                  touch binlog-truncated
                  ;;
              esac
            done
            exit "$build_status"
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        service.DotnetExecutableForTests = executable;
        var reportedOutput = new System.Collections.Concurrent.ConcurrentQueue<string>();
        service.OutputReceived += (_, line) => reportedOutput.Enqueue(line);

        var result = await service.BuildAsync(project, ct: deadline.Token);

        Assert.True(File.Exists(Path.Combine(_root, "binlog-truncated")));
        Assert.Equal(succeeds, result.Succeeded);
        Assert.Empty(result.ProjectOutputs);
        if (!succeeds)
        {
            Assert.Null(result.OutputAssemblyPath);
            Assert.Null(result.OutputRuntimeFramework);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "BC30451");
            return;
        }

        Assert.Equal(originalOutput.AssemblyPath, result.OutputAssemblyPath);
        Assert.Equal("net11.0", result.OutputRuntimeFramework);
        Assert.Contains(Localizer.Get(StringKeys.BuildBinaryLogIncomplete), reportedOutput);
    }

    [AvaloniaFact]
    public async Task SolutionBuildRestoreAndCleanUseTheSelectedPlatform()
    {
        WriteProject("""
            Module Program
                Sub Main()
                End Sub
            End Module
            """);
        var solution = Path.Combine(_root, "Platforms.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Configurations><Platform Name="Any CPU" /><Platform Name="x64" /></Configurations>
              <Project Path="Quiet.vbproj">
                <Platform Solution="*|x64" Project="x64" />
              </Project>
            </Solution>
            """);
        var originalSolution = await File.ReadAllBytesAsync(solution);
        using var model = new MainWindowViewModel();
        await model.OpenSolutionAsync(solution);
        Assert.Equal("Any CPU", model.BuildPlatform);

        await model.SelectBuildPlatformAsync("x64");
        Assert.Equal("x64", model.BuildPlatform);
        model.RememberSession();
        using var reopened = new MainWindowViewModel();
        await reopened.OpenSolutionAsync(solution);
        Assert.Equal("x64", reopened.BuildPlatform);
        await reopened.RestorePackagesAsync();
        Assert.Equal(Localizer.Get(StringKeys.StatusPackagesRestored), reopened.StatusMessage);

        await reopened.BuildCommand.ExecuteAsync(null);
        var outputPath = Path.Combine(_root, "bin", "x64", "Debug", "net10.0", "Quiet.dll");
        Assert.True(File.Exists(outputPath), string.Join(Environment.NewLine, reopened.BuildOutput));
        Assert.True(await reopened.CleanAsync());
        Assert.False(File.Exists(outputPath));
        Assert.Equal(originalSolution, await File.ReadAllBytesAsync(solution));

        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Configurations><Platform Name="Any CPU" /></Configurations>
              <Project Path="Quiet.vbproj" />
            </Solution>
            """);
        await reopened.OpenSolutionAsync(solution);
        Assert.Equal("Any CPU", reopened.BuildPlatform);
    }

    [AvaloniaFact]
    public async Task RestoreMenuUsesTheSelectedSolutionConfiguration()
    {
        var project = Path.Combine(_root, "RestoreProbe.vbproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RecordRestoreConfiguration" BeforeTargets="CollectPackageReferences">
                <WriteLinesToFile File="restore-configuration.txt" Lines="$(Configuration)" Overwrite="true" />
              </Target>
            </Project>
            """);
        var solution = Path.Combine(_root, "RestoreProbe.slnx");
        await File.WriteAllTextAsync(solution, """<Solution><Project Path="RestoreProbe.vbproj" /></Solution>""");
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(solution);
        await viewModel.ChangeConfigurationAsync("Release");

        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuBuild), Localizer.Get(StringKeys.MenuBuildRestorePackages));

        var marker = Path.Combine(_root, "restore-configuration.txt");
        var restored = Localizer.Get(StringKeys.StatusPackagesRestored);
        for (var attempt = 0; attempt < 300 && viewModel.StatusMessage != restored; attempt++)
            await host.SettleAsync(1);
        Assert.True(viewModel.StatusMessage == restored, string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.Equal("Release", (await File.ReadAllTextAsync(marker)).Trim());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedRestoreDoesNotStartWhenItsSelectionChangesOrItIsCancelled(bool cancel)
    {
        var project = Path.Combine(_root, "QueuedRestore.vbproj");
        var marker = Path.Combine(_root, "restore-started.txt");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RecordRestore" BeforeTargets="CollectPackageReferences">
                <WriteLinesToFile File="restore-started.txt" Lines="$(Configuration)" Overwrite="true" />
              </Target>
            </Project>
            """);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        Task restore;
        using (await viewModel.BuildGate.AcquireAsync("fixture build"))
        {
            restore = viewModel.RestorePackagesAsync();
            Assert.False(restore.IsCompleted);
            if (cancel)
            {
                viewModel.Operations.CancelCurrent();
                await restore.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                await viewModel.ChangeConfigurationAsync("Release");
            }
        }

        await restore;

        Assert.False(File.Exists(marker));
        Assert.Null(viewModel.Operations.Current);
        Assert.Equal(Localizer.Get(cancel ? StringKeys.StatusPackageRestoreStopped
            : StringKeys.StatusPackageRestoreSelectionChanged), viewModel.StatusMessage);
        if (cancel)
        {
            await viewModel.RestorePackagesAsync();
            Assert.Equal(Localizer.Get(StringKeys.StatusPackagesRestored), viewModel.StatusMessage);
            Assert.Equal("Debug", (await File.ReadAllTextAsync(marker)).Trim());
        }
    }

    [AvaloniaFact]
    public async Task CancellingAnActiveRestoreStopsMSBuildAndAllowsAnotherRestore()
    {
        var project = Path.Combine(_root, "ActiveRestore.vbproj");
        var block = Path.Combine(_root, "block-restore");
        var started = Path.Combine(_root, "restore-started.txt");
        var completed = Path.Combine(_root, "restore-completed.txt");
        await File.WriteAllTextAsync(block, "");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RecordRestore" BeforeTargets="CollectPackageReferences">
                <WriteLinesToFile File="restore-started.txt" Lines="started" Overwrite="true" />
                <Exec Condition="Exists('block-restore') and '$(OS)' == 'Windows_NT'"
                      Command="powershell -NoProfile -Command &quot;Start-Sleep -Seconds 30&quot;" />
                <Exec Condition="Exists('block-restore') and '$(OS)' != 'Windows_NT'" Command="sleep 30" />
                <WriteLinesToFile File="restore-completed.txt" Lines="completed" Overwrite="true" />
              </Target>
            </Project>
            """);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        var restore = viewModel.RestorePackagesAsync();
        try
        {
            for (var attempt = 0; attempt < 200 && !File.Exists(started); attempt++)
                await host.SettleAsync(1);
            Assert.True(File.Exists(started), string.Join(Environment.NewLine, viewModel.BuildOutput));
            Assert.False(restore.IsCompleted);
        }
        finally
        {
            viewModel.Operations.CancelCurrent();
            await restore.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.False(File.Exists(completed));
        Assert.Null(viewModel.Operations.Current);
        Assert.Equal(Localizer.Get(StringKeys.StatusPackageRestoreStopped), viewModel.StatusMessage);

        File.Delete(block);
        await viewModel.RestorePackagesAsync();

        Assert.True(File.Exists(completed));
        Assert.Equal(Localizer.Get(StringKeys.StatusPackagesRestored), viewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task ActiveRestoreClearsItsStatusAfterTheConfigurationChanges()
    {
        var project = Path.Combine(_root, "ChangingRestore.vbproj");
        var started = Path.Combine(_root, "changing-restore-started.txt");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="HoldRestore" BeforeTargets="CollectPackageReferences">
                <WriteLinesToFile File="changing-restore-started.txt" Lines="started" Overwrite="true" />
                <Exec Condition="'$(OS)' == 'Windows_NT'" Command="powershell -NoProfile -Command &quot;Start-Sleep -Seconds 3&quot;" />
                <Exec Condition="'$(OS)' != 'Windows_NT'" Command="sleep 3" />
              </Target>
            </Project>
            """);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        var restore = viewModel.RestorePackagesAsync();
        for (var attempt = 0; attempt < 200 && !File.Exists(started); attempt++)
            await host.SettleAsync(1);
        Assert.True(File.Exists(started), string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.False(restore.IsCompleted);

        await viewModel.ChangeConfigurationAsync("Release");
        await restore.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(Localizer.Get(StringKeys.StatusPackageRestoreSelectionChanged), viewModel.StatusMessage);
        Assert.Null(viewModel.Operations.Current);
    }

    [AvaloniaFact]
    public async Task RestoreReportsTheProjectDiagnosticAndClearsItAfterRetry()
    {
        var project = Path.Combine(_root, "RestoreProbe.vbproj");
        var failureMarker = Path.Combine(_root, "fail-restore");
        await File.WriteAllTextAsync(failureMarker, "");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RejectRestore" BeforeTargets="CollectPackageReferences" Condition="Exists('fail-restore')">
                <Error Code="NU1101" File="$(MSBuildProjectFullPath)" Text="Fixture package could not be found." />
              </Target>
            </Project>
            """);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        var earlierBuild = new IdeDiagnostic("BC42024", "Previous build warning", DiagnosticSeverity.Warning,
            null, 0, 0, project);
        viewModel.Diagnostics.Add(earlierBuild);

        await viewModel.RestorePackagesAsync();

        Assert.Equal(Localizer.Get(StringKeys.StatusPackageRestoreFailed), viewModel.StatusMessage);
        var failure = Assert.Single(viewModel.Diagnostics, diagnostic => diagnostic.Id == "NU1101");
        Assert.True(PathIdentity.Same(project, Assert.IsType<string>(failure.ProjectPath)));
        File.Delete(failureMarker);

        await viewModel.RestorePackagesAsync();

        Assert.Equal(Localizer.Get(StringKeys.StatusPackagesRestored), viewModel.StatusMessage);
        Assert.DoesNotContain(viewModel.Diagnostics, diagnostic => diagnostic.Id == "NU1101");
        Assert.Contains(earlierBuild, viewModel.Diagnostics);
    }

    [Fact]
    public async Task ASuccessfulBuildShowsTheAssemblyAndNotTheCompilersCommandLine()
    {
        var project = WriteProject("Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");

        var service = new MsBuildBuildService();
        var lines = new List<string>();
        service.OutputReceived += (_, line) => { lock (lines) lines.Add(line); };

        var result = await service.BuildAsync(project);

        Assert.True(result.Succeeded);
        Assert.True(File.Exists(result.OutputAssemblyPath));
        var projectOutput = Assert.Single(result.ProjectOutputs);
        Assert.True(PathIdentity.Same(project, projectOutput.ProjectPath));
        Assert.Equal(result.OutputAssemblyPath, projectOutput.AssemblyPath);
        string output;
        lock (lines) output = string.Join("\n", lines);
        Assert.DoesNotContain("BuildResponseFile", output, StringComparison.Ordinal);
        Assert.DoesNotContain("/reference:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("named pipe", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Quiet -> ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildOutputRecordsTheRuntimeSelectedByProjectProperties()
    {
        var project = WriteProject("Module Program\n    Sub Main()\n    End Sub\nEnd Module\n");
        var runtime = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        var source = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, source.Replace("</Project>", $"""
            <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0'">
              <RuntimeIdentifier>{runtime}</RuntimeIdentifier>
              <SelfContained>false</SelfContained>
              <UseAppHost>false</UseAppHost>
            </PropertyGroup>
            </Project>
            """, StringComparison.Ordinal));

        var result = await new MsBuildBuildService().BuildAsync(project);

        Assert.True(result.Succeeded);
        var output = Assert.Single(result.ProjectOutputs);
        Assert.Equal("net10.0", output.TargetFramework);
        Assert.Equal(runtime, output.RuntimeIdentifier);
        Assert.Contains(runtime, output.AssemblyPath, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ABuildReportsBothProjectsWhenTheirOutputsShareADirectory()
    {
        var firstDirectory = Directory.CreateDirectory(Path.Combine(_root, "Quiet")).FullName;
        var firstProject = WriteProject("Module Program\n    Sub Main()\n    End Sub\nEnd Module\n", firstDirectory);
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_root, "Library")).FullName;
        var secondProject = Path.Combine(secondDirectory, "Library.vbproj");
        File.WriteAllText(secondProject, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputPath>../Quiet/bin/Debug</OutputPath>
              </PropertyGroup>
            </Project>
            """);

        var solution = Path.Combine(_root, "Multiple.slnx");
        File.WriteAllText(solution, """
            <Solution>
              <Project Path="Quiet/Quiet.vbproj" />
              <Project Path="Library/Library.vbproj" />
            </Solution>
            """);

        var result = await new MsBuildBuildService().BuildAsync(solution);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.ProjectOutputs.Count);
        var firstOutput = Assert.Single(result.ProjectOutputs, output => PathIdentity.Same(firstProject, output.ProjectPath));
        var secondOutput = Assert.Single(result.ProjectOutputs, output => PathIdentity.Same(secondProject, output.ProjectPath));
        Assert.Equal("Quiet.dll", Path.GetFileName(firstOutput.AssemblyPath));
        Assert.Equal("Library.dll", Path.GetFileName(secondOutput.AssemblyPath));
        Assert.Equal(Path.GetDirectoryName(firstOutput.AssemblyPath), Path.GetDirectoryName(secondOutput.AssemblyPath));

        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(solution);

        var liveOutputs = new Dictionary<string, string>(PathIdentity.Comparer);
        using var liveSubscription = viewModel.SubscribeToSuccessfulBuilds((project, assembly, _) =>
            liveOutputs.Add(project, assembly));
        await viewModel.BuildCommand.ExecuteAsync(null);
        Assert.DoesNotContain(viewModel.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var replayedOutputs = new Dictionary<string, string>(PathIdentity.Comparer);
        using var replayedSubscription = viewModel.SubscribeToSuccessfulBuilds((project, assembly, _) =>
            replayedOutputs.Add(project, assembly));

        Assert.Equal(2, liveOutputs.Count);
        Assert.Equal(liveOutputs.OrderBy(output => output.Key), replayedOutputs.OrderBy(output => output.Key));
        Assert.Contains(liveOutputs, output => PathIdentity.Same(secondProject, output.Key)
            && Path.GetFileName(output.Value) == "Library.dll");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildFromThePreviousSelectionDoesNotPublishDesignerOutputs(bool reopenProject)
    {
        var project = Path.Combine(_root, "ChangingBuild.vbproj");
        var marker = Path.Combine(_root, "build-started.txt");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="HoldBuild" BeforeTargets="Build">
                <WriteLinesToFile File="build-started.txt" Lines="$(Configuration)" Overwrite="true" />
                <Exec Condition="'$(OS)' == 'Windows_NT'" Command="powershell -NoProfile -Command &quot;Start-Sleep -Seconds 3&quot;" />
                <Exec Condition="'$(OS)' != 'Windows_NT'" Command="sleep 3" />
              </Target>
            </Project>
            """);
        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await model.OpenSolutionAsync(project);
        Assert.True(await model.BuildProjectForTestsAsync());
        File.Delete(marker);
        var notifications = new List<string?>();
        using var subscription = model.SubscribeToProjectOutputs((_, output, _) => notifications.Add(output));
        Assert.NotNull(Assert.Single(notifications));
        notifications.Clear();

        var build = model.BuildProjectForTestsAsync();
        for (var attempt = 0; attempt < 300 && !File.Exists(marker); attempt++)
            await host.SettleAsync(1);
        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, model.BuildOutput));
        Assert.False(build.IsCompleted);

        if (reopenProject)
            await model.OpenSolutionAsync(project);
        else
            await model.ChangeConfigurationAsync("Release");
        Assert.False(await build.WaitAsync(TimeSpan.FromSeconds(20)));

        var replayedOutputs = new List<string?>();
        using var replay = model.SubscribeToProjectOutputs((_, output, _) => replayedOutputs.Add(output));
        if (reopenProject)
        {
            Assert.Empty(notifications);
            Assert.Empty(replayedOutputs);
        }
        else
        {
            Assert.Null(Assert.Single(notifications));
            Assert.Null(Assert.Single(replayedOutputs));
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheBuildContextClearsThePreviousBuildErrors(bool openAnotherProject)
    {
        var firstProject = Path.Combine(_root, "Broken.vbproj");
        await File.WriteAllTextAsync(firstProject, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RejectBuild" BeforeTargets="Build" Condition="'$(Configuration)' == 'Debug'">
                <Error Code="BASALT9001" File="$(MSBuildProjectFullPath)" Text="Fixture build failure." />
              </Target>
            </Project>
            """);
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_root, "Next")).FullName;
        var secondProject = WriteProject("Module Program\n    Sub Main()\n    End Sub\nEnd Module\n", secondDirectory);
        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await model.OpenSolutionAsync(firstProject);
        Assert.False(await model.BuildProjectForTestsAsync());
        var failure = Assert.Single(model.Diagnostics, diagnostic => diagnostic.Id == "BASALT9001");
        Assert.True(PathIdentity.Same(firstProject, Assert.IsType<string>(failure.ProjectPath)));

        if (openAnotherProject)
            await model.OpenSolutionAsync(secondProject);
        else
            await model.ChangeConfigurationAsync("Release");

        Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Id == "BASALT9001");
        Assert.True(await model.BuildProjectForTestsAsync(), string.Join(Environment.NewLine, model.BuildOutput));
    }

    [AvaloniaFact]
    public void SuccessfulBuildsReportOneLatestOutputPerProjectAcrossAliases()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links can require additional permissions.");

        var project = WriteProject("");
        var alias = Path.Combine(_root, "Alias.vbproj");
        File.CreateSymbolicLink(alias, project);
        var firstAssembly = Path.Combine(_root, "First.dll");
        var latestAssembly = Path.Combine(_root, "Latest.dll");

        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        var liveOutputs = new List<string>();
        using var liveSubscription = model.SubscribeToSuccessfulBuilds((_, output, _) => liveOutputs.Add(output));
        model.ApplySuccessfulBuild(new BuildResult(true, [], firstAssembly, TimeSpan.Zero)
        {
            ProjectOutputs = [new(project, firstAssembly), new(alias, firstAssembly)]
        }, project, project);
        model.ApplySuccessfulBuild(new BuildResult(true, [], latestAssembly, TimeSpan.Zero)
        {
            ProjectOutputs = [new(alias, latestAssembly)]
        }, alias, project);

        var replayedOutputs = new List<string>();
        using var replayedSubscription = model.SubscribeToSuccessfulBuilds((_, output, _) => replayedOutputs.Add(output));
        Assert.Equal(new[] { firstAssembly, latestAssembly }, liveOutputs);
        Assert.Equal(latestAssembly, Assert.Single(replayedOutputs));
    }

    [Fact]
    public async Task AFailedBuildStillReportsEachErrorOnItsLine()
    {
        var project = WriteProject("Module Program\n    Sub Main()\n        Dim x As Integer = y\n    End Sub\nEnd Module\n");

        var result = await new MsBuildBuildService().BuildAsync(project);

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("BC30451", error.Id);
        Assert.Equal(3, error.Line);
    }
}
