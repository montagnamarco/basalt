using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Workspace;
using Basalt.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Immediate;

namespace Basalt.Mcp.Tools;

/// <summary>Everything that runs code of the workspace: builds, tests, the program and the Immediate window.</summary>
internal sealed class BuildTools(WorkspaceSession session)
{
    private const int MaxDiagnostics = 100;
    private const int DefaultRunSeconds = 60;
    private const int MaxRunSeconds = 600;

    public IEnumerable<McpTool> Create()
    {
        yield return Build("build", "Build",
            "Build a project or solution and return its errors and warnings.",
            (target, configuration, ct) => session.Builds.BuildAsync(target, configuration, ct));

        yield return Build("restore", "Restore packages",
            "Restore the NuGet packages of a project or solution. It may download them.",
            (target, configuration, ct) => session.Builds.RestoreAsync(target, configuration, ct));

        yield return Build("clean", "Clean",
            "Delete the build output of a project or solution.",
            (target, configuration, ct) => session.Builds.CleanAsync(target, configuration, ct));

        yield return new McpTool("list_tests", "List tests",
            "Build a test project and list its tests by full name.",
            Schema.Object([TestProject()]), ListTestsAsync)
        {
            Requires = McpPermissions.Execute,
            IsIdempotent = true
        };

        yield return new McpTool("run_tests", "Run tests",
            "Build a test project, run its tests and report the failures with messages and stack traces.",
            Schema.Object(
                [TestProject(),
                 ("tests", Schema.Texts("Full names from list_tests; omit to run all.")),
                 ("filter", Schema.Text("A dotnet test filter instead of names, such as FullyQualifiedName~Orders."))]),
            RunTestsAsync)
        {
            Requires = McpPermissions.Execute
        };

        yield return new McpTool("run_project", "Run the program",
            "Build a project, run it and return its output and exit code. It is stopped at the timeout, so a web "
          + "site or a window can be started only to see what it prints.",
            Schema.Object(
                [("project", Schema.Text("Project file; default: the startup project.")),
                 Configuration(),
                 ("arguments", Schema.Texts("Command-line arguments of the program.")),
                 ("timeout_seconds", Schema.Integer($"Default {DefaultRunSeconds}, at most {MaxRunSeconds}."))]),
            RunProjectAsync)
        {
            Requires = McpPermissions.Execute,
            IsDestructive = true
        };

        yield return new McpTool("evaluate_vb", "Evaluate Visual Basic",
            "Run one line of Visual Basic against the built startup project, like the Immediate window: "
          + "'? expression' prints a value, anything else runs as a statement. It stops after 10 seconds.",
            Schema.Object(
                [("code", Schema.Text("For example: ? New Order().Total")),
                 ("project", Schema.Text("Project file; default: the startup project."))],
                "code"),
            EvaluateAsync)
        {
            Requires = McpPermissions.Execute,
            IsDestructive = true
        };
    }

    private static (string, JsonObject) Configuration() => ("configuration", Schema.Text("Default Debug."));

    private static (string, JsonObject) TestProject() => ("project", Schema.Text("Test project file; default: the startup project."));

    private McpTool Build(
        string name, string title, string description,
        Func<string, string, CancellationToken, Task<BuildResult>> run) =>
        new(name, title, description,
            Schema.Object([("target", Schema.Text("Project or solution file; default: the open solution.")), Configuration()]),
            async (arguments, progress, ct) =>
            {
                var target = session.ResolveBuildTarget(arguments.OptionalText("target"));
                var configuration = ConfigurationOf(arguments);

                var result = await GatedAsync(name, progress, () => run(target, configuration, ct), ct).ConfigureAwait(false);
                var report = Report(title, result);
                return report with { Text = report.Text + await UnsavedNoteAsync(ct).ConfigureAwait(false) };
            })
        {
            Requires = McpPermissions.Execute,
            IsIdempotent = true
        };

    /// <summary>A build reads the disk, so text not saved yet explains a result that looks wrong.</summary>
    private async Task<string> UnsavedNoteAsync(CancellationToken ct)
    {
        if (session.Editor is null) return "";

        var state = await session.Editor.GetStateAsync(ct).ConfigureAwait(false);

        return state.UnsavedFiles.Count == 0
            ? ""
            : $"Not included, unsaved in the editor: {string.Join(", ", state.UnsavedFiles.Where(session.IsVisible).Select(session.RelativeOf))}\n";
    }

    private static string ConfigurationOf(ToolArguments arguments)
    {
        var configuration = arguments.OptionalText("configuration") ?? "Debug";

        // It becomes a command-line argument of dotnet, where "-x" would be an option.
        return configuration.All(character => char.IsLetterOrDigit(character) || character is ' ' or '_' or '.' or '-')
            && char.IsLetterOrDigit(configuration[0])
                ? configuration
                : throw new AiToolException($"'{configuration}' is not a configuration name.");
    }

    /// <summary>Runs a build while no other one runs, passing what it prints on as progress.</summary>
    private async Task<BuildResult> GatedAsync(
        string holder, ProgressReporter progress, Func<Task<BuildResult>> run, CancellationToken ct)
    {
        using var turn = await session.BuildGate
            .AcquireAsync(holder, current => progress.Report($"Waiting for {current}"), ct)
            .ConfigureAwait(false);

        session.Builds.OutputReceived += OnOutput;

        try
        {
            return await run().ConfigureAwait(false);
        }
        finally
        {
            session.Builds.OutputReceived -= OnOutput;
        }

        void OnOutput(object? sender, string line) => progress.Report(Shown(line));
    }

    private McpToolResult Report(string title, BuildResult result)
    {
        var errors = result.Diagnostics.Count(item => item.Severity == DiagnosticSeverity.Error);
        var warnings = result.Diagnostics.Count(item => item.Severity == DiagnosticSeverity.Warning);
        var text = new StringBuilder();

        text.Append(title).Append(result.Succeeded ? " succeeded" : " failed")
            .Append($" in {result.Duration.TotalSeconds:0.0}s: {errors} error(s), {warnings} warning(s).\n");

        // The same finding is printed once per target framework and again in the summary.
        var shown = result.Diagnostics
            .DistinctBy(item => (item.Id, item.FilePath, item.Line, item.Column, item.Message))
            .OrderByDescending(item => item.Severity)
            .Take(MaxDiagnostics);

        foreach (var item in shown) text.Append(Shown(item.ToString())).Append('\n');

        return new McpToolResult(text.ToString(), IsError: !result.Succeeded);
    }

    /// <summary>Paths as the other tools take them: relative to the root.</summary>
    private string Shown(string text) => text.Replace(session.RootDirectory + Path.DirectorySeparatorChar, "");

    private async Task<McpToolResult> ListTestsAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        var project = session.ResolveProject(arguments.OptionalText("project"));
        progress.Report("Building the tests");

        var tests = await session.Tests.DiscoverAsync(project, ct).ConfigureAwait(false);

        return new McpToolResult(tests.Count == 0
            ? "No tests were found. If the project does not build, build reports why."
            : string.Join('\n', tests.Select(test => test.FullyQualifiedName)));
    }

    private async Task<McpToolResult> RunTestsAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        var project = session.ResolveProject(arguments.OptionalText("project"));
        var names = arguments.Texts("tests");
        var filter = arguments.OptionalText("filter");

        if (names.Count > 0 && filter is not null) throw new AiToolException("Give tests or filter, not both.");
        if (names.Count > 0) filter = Basalt.Workspace.Testing.DotnetTestService.FilterFor(names);

        progress.Report("Building and running the tests");
        session.Tests.OutputReceived += OnOutput;

        try
        {
            var results = await session.Tests.RunAsync(project, filter, ct).ConfigureAwait(false);
            return Report(results);
        }
        finally
        {
            session.Tests.OutputReceived -= OnOutput;
        }

        void OnOutput(object? sender, string line) => progress.Report(Shown(line));
    }

    private McpToolResult Report(IReadOnlyList<TestResult> results)
    {
        // "0 failed" for a run that never started would read as success.
        if (results.Count == 0)
            return new McpToolResult("No test ran: none matched, or the project does not build.", IsError: true);

        var failed = results.Where(result => result.Outcome == TestOutcome.Failed).ToList();
        var passed = results.Count(result => result.Outcome == TestOutcome.Passed);
        var skipped = results.Count(result => result.Outcome == TestOutcome.Skipped);
        var text = new StringBuilder($"{passed} passed, {failed.Count} failed, {skipped} skipped.\n");

        foreach (var result in failed)
        {
            text.Append($"\nFAILED {result.FullyQualifiedName}\n");
            if (result.Message is { } message) text.Append(message.Trim()).Append('\n');
            if (result.StackTrace is { } stackTrace) text.Append(Shown(stackTrace.TrimEnd())).Append('\n');
        }

        return new McpToolResult(text.ToString());
    }

    private async Task<McpToolResult> RunProjectAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        var project = session.ResolveProject(arguments.OptionalText("project"));
        var configuration = ConfigurationOf(arguments);
        var seconds = Math.Clamp(arguments.OptionalInteger("timeout_seconds") ?? DefaultRunSeconds, 1, MaxRunSeconds);

        var build = await GatedAsync("run_project", progress,
            () => session.Builds.BuildAsync(project, configuration, ct), ct).ConfigureAwait(false);
        if (!build.Succeeded) return Report("Build", build);

        var buildArguments = await session.Builds.Compatibility.GetArgumentsAsync(project, ct).ConfigureAwait(false);
        var command = ProjectRunCommand.ForSdk(project, configuration, buildArguments);
        var startInfo = DotnetProcess.CreateStartInfo(command.WorkingDirectory);

        foreach (var argument in command.Arguments) startInfo.ArgumentList.Add(argument);
        startInfo.ArgumentList.Add("--");
        foreach (var argument in arguments.Texts("arguments")) startInfo.ArgumentList.Add(argument);

        progress.Report("Running");
        var result = await ChildProcessRunner
            .RunAsync(startInfo, TimeSpan.FromSeconds(seconds), ct)
            .ConfigureAwait(false);

        var text = new StringBuilder();
        text.Append(result.TimedOut ? $"Stopped after {seconds}s.\n" : $"Exit code {result.ExitCode}.\n");
        if (result.Output.Length > 0) text.Append("\nOutput:\n").Append(result.Output).Append('\n');
        if (result.Error.Length > 0) text.Append("\nErrors:\n").Append(result.Error).Append('\n');

        return new McpToolResult(text.ToString());
    }

    private async Task<McpToolResult> EvaluateAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        var project = session.ResolveProject(arguments.OptionalText("project"));

        var evaluator = new ImmediateEvaluator(async token =>
        {
            var build = await GatedAsync("evaluate_vb", progress,
                () => session.Builds.BuildAsync(project, "Debug", token), token).ConfigureAwait(false);

            return new ImmediateTarget(
                build.OutputAssemblyPath, project, build.Succeeded ? null : Report("Build", build).Text);
        });

        var outcome = await evaluator
            .EvaluateAsync(ImmediateInput.Parse(arguments.Text("code")), ct)
            .ConfigureAwait(false);

        return new McpToolResult(outcome.Text.Length > 0 ? outcome.Text : "(no output)", outcome.IsProblem);
    }
}
