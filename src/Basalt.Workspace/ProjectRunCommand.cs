using System.Text.Json;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using Basalt.Workspace.Immediate;

namespace Basalt.Workspace;

internal sealed record ProjectRunCommand(string Program, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    public static ProjectRunCommand ForSdk(
        string projectPath, string configuration, IReadOnlyList<string> buildArguments) =>
        new("dotnet", ["run", "--project", projectPath, "-c", configuration, "--no-build", .. buildArguments],
            Path.GetDirectoryName(Path.GetFullPath(projectPath))!);

    public static async Task<IReadOnlyList<string>> WithBuildOutputAsync(
        IReadOnlyList<string> arguments, ProjectBuildOutput output)
    {
        var selected = string.IsNullOrEmpty(output.TargetFramework)
            ? await WindowsDesktopProjectCompatibility.WithBuiltFrameworkAsync(arguments, output.AssemblyPath).ConfigureAwait(false)
            : [.. arguments, "--framework", output.TargetFramework];

        return string.IsNullOrEmpty(output.RuntimeIdentifier)
            ? selected
            : [.. selected, "--runtime", output.RuntimeIdentifier];
    }

    public static async Task<ProjectRunCommand> ResolveLegacyAsync(
        string projectPath, string configuration, IReadOnlyList<string> buildArguments, LaunchOptions profile)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var evaluation = DotnetProcess.CreateStartInfo(directory);
        foreach (var argument in EvaluationArguments(projectPath, configuration, buildArguments))
            evaluation.ArgumentList.Add(argument);

        // The SDK computes the same command for dotnet run. Evaluate it before
        // adding profile variables so they cannot become MSBuild properties.
        var result = await ChildProcessRunner.RunAsync(evaluation, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.TimedOut || result.Truncated || result.OutputIncomplete)
        {
            var diagnostics = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(diagnostics)
                ? Localizer.Get(StringKeys.StatusNoBuildOutput)
                : diagnostics.Trim());
        }

        // MSBuild may print diagnostics before the property result. Its JSON
        // begins with an unindented brace on a line of its own.
        var jsonStart = result.Output.LastIndexOf("\n{", StringComparison.Ordinal) + 1;
        var json = result.Output.AsMemory(jsonStart).Trim();
        if (json.IsEmpty || json.Span[0] != '{')
            throw new InvalidOperationException(Localizer.Get(StringKeys.StatusNoBuildOutput));

        using var document = JsonDocument.Parse(json);
        var properties = document.RootElement.GetProperty("Properties");
        var program = properties.GetProperty("RunCommand").GetString();
        if (string.IsNullOrWhiteSpace(program))
            throw new InvalidOperationException(Localizer.Get(StringKeys.StatusNoBuildOutput));

        var arguments = DebugLaunchProfile.SplitCommandLine(properties.GetProperty("RunArguments").GetString());
        var sdkDirectory = properties.GetProperty("RunWorkingDirectory").GetString();
        var workingDirectory = profile.WorkingDirectory
            ?? (string.IsNullOrWhiteSpace(sdkDirectory) ? directory : Path.GetFullPath(sdkDirectory, directory));

        return new ProjectRunCommand(program, [.. arguments, .. profile.Arguments], workingDirectory);
    }

    private static IEnumerable<string> EvaluationArguments(
        string projectPath, string configuration, IReadOnlyList<string> buildArguments)
    {
        yield return "msbuild";
        yield return projectPath;
        yield return "-verbosity:quiet";
        yield return "-target:ComputeRunArguments";
        yield return "-getProperty:RunCommand,RunArguments,RunWorkingDirectory";
        yield return $"-p:Configuration={WindowsDesktopProjectCompatibility.Escape(configuration)}";

        // The run command uses CLI switches for the selected inner build.
        // MSBuild takes the same selection as global project properties.
        for (var index = 0; index < buildArguments.Count; index++)
        {
            var argument = buildArguments[index];
            if (argument is "--framework" or "--runtime" && index + 1 < buildArguments.Count)
            {
                var property = argument == "--framework" ? "TargetFramework" : "RuntimeIdentifier";
                var value = buildArguments[++index];
                yield return $"-p:{property}={WindowsDesktopProjectCompatibility.Escape(value)}";
            }
            else
            {
                yield return argument;
            }
        }
    }
}
