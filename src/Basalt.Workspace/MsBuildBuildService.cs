using System.Diagnostics;
using System.Text.RegularExpressions;
using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Workspace.Projects;

namespace Basalt.Workspace;

/// <summary>
/// Builds projects by invoking "dotnet build" as a separate process.
/// Compared to the in-process MSBuild API this isolates build failures from the
/// IDE process and avoids conflicts with the MSBuild assemblies already loaded
/// by Roslyn; the price is having to parse the textual output.
/// </summary>
public sealed partial class MsBuildBuildService : IBuildService
{
    /// <summary>
    /// Lines in the form "path(line,column): error CS0103: message".
    /// MSBuild prepends indentation and, in parallel builds, a "1>" prefix.
    /// </summary>
    [GeneratedRegex(
        @"^(?:\s*\d+>)?\s*(?<file>[^(\n]+?)\((?<line>\d+),(?<col>\d+)\):\s+(?<sev>error|warning)\s+(?<id>[A-Za-z]+[0-9]+):\s+(?<msg>.+?)(?:\s+\[[^\]]+\])?$",
        RegexOptions.Multiline)]
    private static partial Regex DiagnosticPattern { get; }

    /// <summary>
    /// Diagnostics without a position in a source file, for example NuGet or
    /// project errors. MSBuild names the project in front of the message
    /// ("App.vbproj : error NU1102: ...") or in brackets after it, and the
    /// brackets can name the solution instead, so both are captured.
    /// </summary>
    [GeneratedRegex(
        @"^(?:\s*\d+>)?\s*(?:(?<prefix>[^\n]+?)\s:\s)?(?<sev>error|warning)\s+(?<id>[A-Za-z]+[0-9]+):\s+(?<msg>.+?)(?:\s+\[(?<bracket>[^\]]+)\])?$",
        RegexOptions.Multiline)]
    private static partial Regex GlobalDiagnosticPattern { get; }

    public event EventHandler<string>? OutputReceived;

    /// <summary>
    /// The process the last build or restore started. Public because the shell's
    /// tests read the arguments it was given: a build is checked by what it was
    /// asked to run, without running a real one.
    /// </summary>
    public ProcessStartInfo? LastStartInfo { get; private set; }
    public ProcessStartInfo? LastCleanStartInfo { get; private set; }
    internal string? DotnetExecutableForTests { get; set; }

    /// <summary>
    /// Where the properties that retarget a Visual Studio Windows desktop
    /// project onto Basalt.Forms come from. Share one session with the
    /// language service, the run and the test services so that all of them see
    /// the same answer for the opened solution.
    /// </summary>
    public WindowsDesktopCompatibilitySession Compatibility { get; set; } = new();

    // Restore must see the same properties as the build or it writes
    // project.assets.json for the original framework.
    // MSBuild workers can inherit the redirected output pipes. A reused worker
    // can keep those pipes open after the dotnet command exits, which leaves
    // WaitForExitAsync waiting for EOF even though the build has finished.
    public Task<BuildResult> BuildAsync(string projectPath, string configuration = "Debug", CancellationToken ct = default) =>
        BuildAsync(projectPath, configuration, null, ct);

    public async Task<BuildResult> BuildAsync(string projectPath, string configuration, string? platform, CancellationToken ct)
    {
        var compatibilityArguments = await Compatibility.GetArgumentsAsync(projectPath, ct).ConfigureAwait(false);
        var logDirectory = Directory.CreateTempSubdirectory("basalt-build-");
        var logPath = Path.Combine(logDirectory.FullName, "outputs.binlog");

        try
        {
            // Minimal, as Visual Studio shows a build: errors, warnings, the
            // assembly produced and the outcome. "normal" filled the Output
            // panel with the compiler's whole command line and the compiler
            // server's pipe messages; the diagnostics are the same lines.
            // The terminal logger uses a different format, even on a pipe when forced by the environment.
            return await RunAsync(projectPath,
                ["build", projectPath, "-c", configuration, "--nologo", "--tl:off", "-v", "minimal", "-nr:false",
                 $"-bl:{logPath};ProjectImports=None;OmitInitialInfo", .. PlatformArgument(platform), .. compatibilityArguments],
                 ct, logPath).ConfigureAwait(false);
        }
        finally
        {
            try { logDirectory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<BuildResult> RestoreAsync(string projectPath, CancellationToken ct = default)
        => await RunAsync(projectPath,
            ["restore", projectPath, "--nologo", "--tl:off", "-nr:false",
             .. await Compatibility.GetArgumentsAsync(projectPath, ct).ConfigureAwait(false)], ct).ConfigureAwait(false);

    public Task<BuildResult> RestoreAsync(string projectPath, string configuration, CancellationToken ct = default) =>
        RestoreAsync(projectPath, configuration, null, ct);

    public async Task<BuildResult> RestoreAsync(string projectPath, string configuration, string? platform, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        var compatibilityArguments = await Compatibility.GetArgumentsAsync(projectPath, ct).ConfigureAwait(false);
        return await RunAsync(projectPath,
            ["restore", projectPath, "--nologo", "--tl:off", "-nr:false",
             $"-p:Configuration={WindowsDesktopProjectCompatibility.Escape(configuration)}",
             .. PlatformArgument(platform), .. compatibilityArguments],
            ct).ConfigureAwait(false);
    }

    public Task<BuildResult> CleanAsync(string projectPath, string configuration, CancellationToken ct = default) =>
        CleanAsync(projectPath, configuration, null, ct);

    public async Task<BuildResult> CleanAsync(string projectPath, string configuration, string? platform, CancellationToken ct)
        => await RunAsync(projectPath,
            ["clean", projectPath, "-c", configuration, "--nologo", "--tl:off", "-nr:false", .. PlatformArgument(platform),
             .. await Compatibility.GetArgumentsAsync(projectPath, ct).ConfigureAwait(false)], ct).ConfigureAwait(false);

    private static string[] PlatformArgument(string? platform) =>
        platform is null ? [] : [FormatPlatformArgument(platform)];

    public static string FormatPlatformArgument(string platform) =>
        $"-p:Platform={WindowsDesktopProjectCompatibility.Escape(platform)}";

    private async Task<BuildResult> RunAsync(string projectPath, string[] arguments, CancellationToken ct,
        string? buildLog = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var output = new List<string>();

        // The kernel resolves a linked working directory. Keeping a different
        // spelling in the CLI target gives MSBuild two identities for a referenced
        // project, whose parallel builds then contend for the same deps file.
        var requestedDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var physicalDirectory = await Task.Run(() => PathIdentity.Canonical(requestedDirectory), ct).ConfigureAwait(false);
        // A link to the project file itself keeps its SDK project name and
        // source directory; only directory aliases need normalizing here.
        var physicalTargetPath = Path.Combine(physicalDirectory, Path.GetFileName(projectPath));
        arguments[1] = physicalTargetPath;

        var startInfo = DotnetProcess.CreateStartInfo(Path.GetDirectoryName(physicalTargetPath));
        if (DotnetExecutableForTests is { } executable) startInfo.FileName = executable;
        if (arguments[0] == "clean")
            LastCleanStartInfo = startInfo;
        else
            LastStartInfo = startInfo;
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var standardOutputClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var standardErrorClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, e) => Collect(e.Data, standardOutputClosed);
        process.ErrorDataReceived += (_, e) => Collect(e.Data, standardErrorClosed);

        void Collect(string? line, TaskCompletionSource streamClosed)
        {
            if (line is null)
            {
                streamClosed.TrySetResult();
                return;
            }

            lock (output) output.Add(line);
            OutputReceived?.Invoke(this, line);
        }

        // Closed, not inherited: inside the MCP server the input is the client's
        // requests, and a test or build task that reads it would swallow them.
        startInfo.RedirectStandardInput = true;
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            // Exit and pipe EOF are independent when MSBuild workers inherit the streams.
            await exited.Task.WaitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(standardOutputClosed.Task, standardErrorClosed.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            OutputReceived?.Invoke(this, Localizer.Get(StringKeys.BuildOutputIncomplete));
        }
        catch (OperationCanceledException)
        {
            // Cancellation must actually stop the build, not merely stop
            // waiting for it.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception or TimeoutException)
            {
                // A failed termination must not replace the original cancellation.
            }

            throw;
        }

        stopwatch.Stop();

        string combined;
        lock (output) combined = string.Join('\n', output);
        var retargeted = arguments.Any(argument =>
            argument.StartsWith("-p:BeforeMicrosoftNETSdkTargets=", StringComparison.Ordinal));

        var succeeded = process.ExitCode == 0;
        var fallback = succeeded ? FindOutputAssembly(combined, retargeted) : default;

        var projectOutputs = succeeded && buildLog is not null
            ? ReadProjectOutputs(buildLog, projectPath, physicalTargetPath, ct)
            : [];
        string? fallbackRuntimeFramework = null;
        if (projectOutputs.Count == 0 && fallback.Assembly is { } fallbackAssembly)
        {
            fallbackRuntimeFramework = await WindowsDesktopProjectCompatibility.ReadBuiltFrameworkAsync(fallbackAssembly)
                .ConfigureAwait(false) ?? BuildAssemblyFramework.Read(fallbackAssembly);
        }

        return new BuildResult(
            Succeeded: succeeded,
            Diagnostics: ParseDiagnostics(combined),
            OutputAssemblyPath: PreserveRequestedDirectory(fallback.Assembly, projectPath, physicalTargetPath),
            Duration: stopwatch.Elapsed)
        {
            OutputProjectName = fallback.Project,
            OutputRuntimeFramework = fallbackRuntimeFramework,
            ProjectOutputs = projectOutputs
        };
    }

    private IReadOnlyList<ProjectBuildOutput> ReadProjectOutputs(string logPath, string requestedTarget,
        string physicalTarget, CancellationToken cancellationToken)
    {
        if (!File.Exists(logPath)) return [];

        try
        {
            MsBuildEnvironment.EnsureInitialized();
            var droppedRecord = false;
            var outputs = BuildTargetOutputs.Read(logPath, cancellationToken, () => droppedRecord = true);
            if (droppedRecord)
                OutputReceived?.Invoke(this, Localizer.Get(StringKeys.BuildBinaryLogIncomplete));

            return outputs.Select(output => output with
                {
                    ProjectPath = PreserveRequestedDirectory(output.ProjectPath, requestedTarget, physicalTarget)!,
                    AssemblyPath = PreserveRequestedDirectory(output.AssemblyPath, requestedTarget, physicalTarget)!
                })
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            OutputReceived?.Invoke(this, Localizer.Get(StringKeys.BuildBinaryLogIncomplete));
            return [];
        }
    }

    private static string? PreserveRequestedDirectory(string? outputPath, string requestedTarget, string physicalTarget)
    {
        if (outputPath is null)
        {
            return null;
        }

        var physicalDirectory = Path.GetDirectoryName(physicalTarget)!;
        var prefix = Path.EndsInDirectorySeparator(physicalDirectory)
            ? physicalDirectory
            : physicalDirectory + Path.DirectorySeparatorChar;
        if (!outputPath.StartsWith(prefix, PathIdentity.Comparison))
        {
            return outputPath;
        }

        // Roslyn and the open project retain the user's directory spelling.
        // Restore that spelling only if it still identifies the actual output.
        var requestedDirectory = Path.GetDirectoryName(Path.GetFullPath(requestedTarget))!;
        var requestedOutput = Path.Combine(requestedDirectory, outputPath[prefix.Length..]);

        return PathIdentity.Same(requestedOutput, outputPath) ? requestedOutput : outputPath;
    }

    /// <summary>
    /// Extracts the diagnostics from MSBuild's textual output. Public because
    /// the output format is the most fragile part of the service and must be
    /// covered by tests against real output.
    /// </summary>
    public static List<IdeDiagnostic> ParseDiagnostics(string output)
    {
        var results = new List<IdeDiagnostic>();
        var seen = new HashSet<string>();

        // MSBuild on Windows ends its lines with "\r\n". In multiline mode "$"
        // matches only before "\n", so the "\r" defeated the optional
        // "[project]" suffix, the message swallowed it, and the same error
        // repeated by two targets was listed twice.
        output = output.ReplaceLineEndings("\n");

        foreach (Match m in DiagnosticPattern.Matches(output))
        {
            var diagnostic = new IdeDiagnostic(
                m.Groups["id"].Value,
                m.Groups["msg"].Value.Trim(),
                m.Groups["sev"].Value == "error" ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                m.Groups["file"].Value.Trim(),
                int.Parse(m.Groups["line"].Value),
                int.Parse(m.Groups["col"].Value));

            // MSBuild repeats the same diagnostic for every target that propagates it.
            if (seen.Add(DuplicateKey(diagnostic))) results.Add(diagnostic);
        }

        foreach (Match m in GlobalDiagnosticPattern.Matches(output))
        {
            // Lines carrying a location have already been collected above.
            if (DiagnosticPattern.IsMatch(m.Value)) continue;

            var diagnostic = new IdeDiagnostic(
                m.Groups["id"].Value,
                m.Groups["msg"].Value.Trim(),
                m.Groups["sev"].Value == "error" ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                null, 0, 0,
                ProjectPathOf(m.Groups["prefix"].Value, m.Groups["bracket"].Value));

            if (seen.Add(DuplicateKey(diagnostic))) results.Add(diagnostic);
        }

        return results;
    }

    /// <summary>
    /// What makes two diagnostics the same one. ToString leaves out the project
    /// of a position-less diagnostic, so the same NU1102 or BC30738 reported by
    /// two projects would collapse into one row; the project is part of the key.
    /// </summary>
    private static string DuplicateKey(IdeDiagnostic diagnostic) =>
        $"{diagnostic}|{diagnostic.ProjectPath}";

    /// <summary>
    /// The project or solution file a position-less diagnostic is about: the
    /// one in front of the message when MSBuild gives it, else the bracketed
    /// one when that is a project. A bracketed solution alone says nothing
    /// about which project failed, so it does not stand in for one.
    /// </summary>
    private static string? ProjectPathOf(string prefix, string bracket)
    {
        var front = prefix.Trim();
        if (IsBuildFile(front)) return front;

        var behind = bracket.Trim();
        return IsBuildFile(behind) ? behind : null;
    }

    private static bool IsBuildFile(string path) =>
        path.Length > 0 && (SolutionFile.IsProjectFile(path) || SolutionFile.IsSolutionFile(path));

    /// <summary>Extracts the produced assembly path from the "Project -> path.dll" line.</summary>
    private static (string? Assembly, string? Project) FindOutputAssembly(string output, bool retargeted)
    {
        string? selected = null;
        string? selectedProject = null;
        foreach (var line in output.Split('\n').Reverse())
        {
            var arrow = line.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrow < 0) continue;

            var candidate = line[(arrow + 4)..].Trim();
            if (!candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                continue;

            var project = line[..arrow].Trim();
            if (selected is null)
            {
                selected = candidate;
                selectedProject = project;
                if (!retargeted || !HasOutputFramework(candidate, "net10.0")) return (candidate, project);
                continue;
            }

            // A portable multitarget build reports the variants in completion order.
            if (project == selectedProject && HasOutputFramework(candidate, "net11.0")
                && Path.GetFileName(candidate) == Path.GetFileName(selected)
                && Path.GetDirectoryName(Path.GetDirectoryName(candidate))
                    == Path.GetDirectoryName(Path.GetDirectoryName(selected)))
                return (candidate, project);
        }

        return (selected, selectedProject);
    }

    private static bool HasOutputFramework(string assemblyPath, string framework) =>
        Path.GetFileName(Path.GetDirectoryName(assemblyPath)) == framework;
}
