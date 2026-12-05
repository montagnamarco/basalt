using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell.Controls;
using Basalt.Workspace.Testing;

namespace Basalt.Tests;

public sealed partial class UserJourneyDebuggerTests2
{
    private const string XunitProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <RootNamespace></RootNamespace>
            <IsPackable>false</IsPackable>
            <DebugType>portable</DebugType>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
            <PackageReference Include="xunit" Version="2.9.3" />
            <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
          </ItemGroup>
        </Project>
        """;

    private const string XunitSource = """
        Imports Xunit

        Public Class CalcTests
            <Fact>
            Public Sub AddsTwo()
                Dim a As Integer = 2
                Dim b As Integer = a + 2
                Assert.Equal(4, b)
            End Sub
        End Class
        """;

    private static TestNode LeafOf(TestNode node) =>
        node.Test is not null ? node : node.Children.Select(LeafOf).First(n => n is not null);

    [AvaloniaTheory]
    [InlineData("VSTest", false)]
    [InlineData("MSTest", false)]
    [InlineData("NUnit", false)]
    [InlineData("xUnit", false)]
    [InlineData("VSTest", true)]
    [InlineData("MSTest", true)]
    public async Task DebugTestStopsAtABreakpointInsideTheTestAndTheRunThenFinishes(string runner, bool multitarget)
    {
        Assert.SkipWhen(AdapterMissing, "netcoredbg is not installed.");

        var root = Path.Combine(_root, "tests");
        var (projectXml, sourceText) = DebugTestFixture(runner);
        if (runner is "NUnit" or "xUnit")
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "global.json"), $$"""
                {
                  "sdk": { "version": "{{Environment.Version.Major}}.0.100", "rollForward": "latestFeature" },
                  "test": { "runner": "Microsoft.Testing.Platform" }
                }
                """);
        }

        string project;
        string source;
        if (multitarget)
        {
            Directory.CreateDirectory(root);
            project = Path.Combine(root, "CalcTests.vbproj");
            source = Path.Combine(root, "Program.vb");
            await File.WriteAllTextAsync(project,
                projectXml.Replace("<TargetFramework>net10.0</TargetFramework>", "", StringComparison.Ordinal));
            await File.WriteAllTextAsync(source, sourceText);
            await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.props"), """
                <Project>
                  <PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>
                </Project>
                """);
            await NetCoreDebugTargets.BuildProjectAsync(project);
        }
        else
        {
            (project, source, _) = await NetCoreDebugTargets.BuildAsync(
                root, "CalcTests", sourceText, projectXml, $"net{Environment.Version.Major}.0");
        }

        using var host = new TestWindow(project);
        await host.SettleAsync(10);
        var w = host.Window;
        await ((Basalt.Shell.ViewModels.MainWindowViewModel)w.DataContext!).OpenFileAsync(source);
        await host.SettleAsync(8);

        var panel = PanelOf<TestExplorerPanel>(w, f => f.Tests);
        panel.Show([new TestCase("CalcTests.AddsTwo", project)]);
        var leaf = LeafOf(panel.Roots[0]);
        panel.SelectForTests(leaf);

        SetBreakpointWithF9(w, source, 7);

        // Every stop, in order: the first must be the user's breakpoint, not a break in the test host's own code.
        var stops = new List<Basalt.Core.Services.StackFrame>();
        SessionOf(w).Paused += (_, frame) => stops.Add(frame);

        try
        {
            var debugging = w.DebugSelectedTestForTests();
            if (multitarget)
            {
                var title = Localizer.Get(StringKeys.TestDebugFrameworkTitle);
                Assert.True(await PumpUntilAsync(host,
                    () => w.OwnedWindows.Any(dialog => dialog.Title == title) || debugging.IsCompleted,
                    TimeSpan.FromSeconds(30)), OutputOf(w));
                if (debugging.IsFaulted) await debugging;

                var dialog = Assert.Single(w.OwnedWindows, window => window.Title == title);
                var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
                Assert.Equal(new[] { "net8.0", "net10.0" }, picker.Items.Cast<string>());
                picker.SelectedItem = "net10.0";
                var start = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
                start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            // The test host was held, the debugger attached to it, and the breakpoint inside the test is hit.
            await PauseAtAsync(host, 7, source);
            Assert.Contains("AddsTwo", PanelOf<CallStackPanel>(w, f => f.CallStack).Frames[0].Method, StringComparison.Ordinal);

            // The test runner must not insert a stop of its own before the requested breakpoint.
            Assert.Equal(7, stops[0].Line);
            Assert.Equal(source, stops[0].FilePath);

            await SessionOf(w).ContinueAsync();

            Assert.True(await PumpUntilAsync(host, () => debugging.IsCompleted, TimeSpan.FromSeconds(120)),
                "The test run did not finish after the breakpoint: " + StateOf(w, source));
            await debugging;

            // Read from the tree as it is now: a discovery started by the build may have rebuilt the nodes meanwhile.
            var shown = LeafOf(panel.Roots[0]);
            Assert.True(shown.Outcome == TestOutcome.Passed, $"{shown.Outcome}: {shown.Result?.Message}\n{OutputOf(w)}");
            if (multitarget)
            {
                Assert.True(File.Exists(Path.Combine(root, "bin", "Debug", "net10.0", "CalcTests.dll")));
                var testService = Field<DotnetTestService>(w, "_testService");
                Assert.Contains(testService.LastStartInfo!.ArgumentList,
                    argument => argument == "net10.0" || argument.EndsWith("/net10.0/CalcTests.dll", StringComparison.Ordinal));
            }
        }
        finally
        {
            await w.StopDebuggingForTests();
        }
    }

    private static (string Project, string Source) DebugTestFixture(string runner) => runner switch
    {
        "MSTest" => ("""
            <Project Sdk="MSTest.Sdk/3.9.3">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """, XunitSource
                .Replace("Imports Xunit", "Imports Microsoft.VisualStudio.TestTools.UnitTesting", StringComparison.Ordinal)
                .Replace("Public Class", "<TestClass> Public Class", StringComparison.Ordinal)
                .Replace("<Fact>", "<TestMethod>", StringComparison.Ordinal)
                .Replace("Assert.Equal(", "Assert.AreEqual(", StringComparison.Ordinal)),
        "NUnit" => ("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
                <EnableNUnitRunner>true</EnableNUnitRunner>
                <IsTestProject>true</IsTestProject>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="NUnit" Version="4.3.2" />
                <PackageReference Include="NUnit3TestAdapter" Version="5.0.0" />
                <PackageReference Include="Microsoft.Testing.Platform.MSBuild" Version="1.7.3" />
                <PackageReference Include="Microsoft.Testing.Extensions.VSTestBridge" Version="1.7.3" />
                <PackageReference Include="Microsoft.Testing.Extensions.TrxReport" Version="1.7.3" />
              </ItemGroup>
            </Project>
            """, XunitSource.Replace("Imports Xunit", "Imports NUnit.Framework", StringComparison.Ordinal)
                .Replace("Public Class", "<TestFixture> Public Class", StringComparison.Ordinal)
                .Replace("<Fact>", "<Test>", StringComparison.Ordinal)
                .Replace("Assert.Equal(4, b)", "Assert.That(b, [Is].EqualTo(4))", StringComparison.Ordinal)),
        "xUnit" => ("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
                <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="xunit.v3" Version="3.2.2" />
              </ItemGroup>
            </Project>
            """, XunitSource),
        _ => (XunitProject, XunitSource)
    };

    [AvaloniaFact]
    public async Task StoppingMtpBeforeAttachKillsTheWaitingProcessAndAllowsRetry()
    {
        Assert.SkipWhen(AdapterMissing, "netcoredbg is not installed.");

        var root = Path.Combine(_root, "tests");
        var (projectXml, sourceText) = DebugTestFixture("MSTest");
        var (project, source, _) = await NetCoreDebugTargets.BuildAsync(
            root, "CalcTests", sourceText, projectXml, $"net{Environment.Version.Major}.0");

        using var host = new TestWindow(project);
        var window = host.Window;
        await host.SettleAsync(10);
        await ((Basalt.Shell.ViewModels.MainWindowViewModel)window.DataContext!).OpenFileAsync(source);
        await host.SettleAsync(8);

        var panel = PanelOf<TestExplorerPanel>(window, factory => factory.Tests);
        panel.Show([new TestCase("CalcTests.AddsTwo", project)]);
        panel.SelectForTests(LeafOf(panel.Roots[0]));
        SetBreakpointWithF9(window, source, 7);

        var service = Field<DotnetTestService>(window, "_testService");
        var originalReader = service.HostLineReader;
        var waiting = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.HostLineReader = line =>
        {
            if (originalReader(line) is { } processId) waiting.TrySetResult(processId);

            return null;
        };
        var attaches = 0;
        SessionOf(window).Started += (_, _) => attaches++;

        try
        {
            var run = window.DebugSelectedTestForTests();
            Assert.True(await PumpUntilAsync(host, () => waiting.Task.IsCompleted, TimeSpan.FromSeconds(30)),
                OutputOf(window));
            using var process = Process.GetProcessById(await waiting.Task);
            Assert.False(process.HasExited);
            Assert.Contains(process.Id, service.RunningProcessIds);

            await window.StopDebuggingForTests();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, attaches);
            Assert.False(SessionOf(window).IsRunning);
            Assert.DoesNotContain(process.Id, service.RunningProcessIds);

            service.HostLineReader = originalReader;
            panel.SelectForTests(LeafOf(panel.Roots[0]));
            var retry = window.DebugSelectedTestForTests();
            await PauseAtAsync(host, 7, source);
            await SessionOf(window).ContinueAsync();
            Assert.True(await PumpUntilAsync(host, () => retry.IsCompleted, TimeSpan.FromSeconds(30)), OutputOf(window));
            await retry;

            Assert.Equal(TestOutcome.Passed, LeafOf(panel.Roots[0]).Outcome);
        }
        finally
        {
            service.HostLineReader = originalReader;
            await window.StopDebuggingForTests();
        }
    }

    [AvaloniaFact]
    public async Task StopDebuggingBeforeTheHostIsHeardOfEndsTheRunAndAttachesToNothing()
    {
        Assert.SkipWhen(AdapterMissing, "netcoredbg is not installed.");

        var (project, source, _) = await NetCoreDebugTargets.BuildAsync(
            Path.Combine(_root, "tests"), "CalcTests", UserJourneyDebuggerTests2Sources.Tests, UserJourneyDebuggerTests2Sources.TestProject);

        using var host = new TestWindow(project);
        await host.SettleAsync(10);
        var w = host.Window;
        await ((Basalt.Shell.ViewModels.MainWindowViewModel)w.DataContext!).OpenFileAsync(source);
        await host.SettleAsync(8);

        var panel = PanelOf<TestExplorerPanel>(w, f => f.Tests);
        panel.Show([new TestCase("CalcTests.AddsTwo", project)]);
        panel.SelectForTests(LeafOf(panel.Roots[0]));
        SetBreakpointWithF9(w, source, 7);

        var attaches = 0;
        SessionOf(w).Started += (_, _) => attaches++;

        var debugging = w.DebugSelectedTestForTests();

        // The run is under way (building), and no host has been heard of yet: Shift+F5 now.
        Assert.True(await PumpUntilAsync(host,
            () => Field<object?>(w, "_debugTestRun") is not null, TimeSpan.FromSeconds(30)));
        await w.StopDebuggingForTests();

        Assert.True(await PumpUntilAsync(host, () => debugging.IsCompleted, TimeSpan.FromSeconds(60)),
            "Stopping did not end the held test run: " + StateOf(w, source));
        await debugging;

        // Nothing attached afterwards, and the debugger is not left on a host that is gone.
        await host.SettleAsync(10);
        Assert.Equal(0, attaches);
        Assert.False(SessionOf(w).IsRunning);
    }
}
