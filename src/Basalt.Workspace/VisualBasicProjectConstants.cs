using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace;

/// <summary>Retains compiler constants before MSBuild task items normalize Unix backslashes.</summary>
internal sealed class VisualBasicProjectConstants : IDisposable
{
    private readonly string _logDirectory = Path.Combine(
        Path.GetTempPath(), "basalt-compiler-constants", Guid.NewGuid().ToString("N"));
    private readonly List<string> _unrecoveredProjects = [];

    private int _logCount;
    // The remote build host accepts BinaryLogger; each evaluation must retain its compiler command line.
    internal BinaryLogger Logger => new()
    {
        Parameters = Path.Combine(_logDirectory, $"compiler-{++_logCount}.binlog") + ";ProjectImports=None;OmitInitialInfo"
    };
    internal IReadOnlyList<string> UnrecoveredProjects => _unrecoveredProjects;

    internal VisualBasicProjectConstants()
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_logDirectory);
        else
            Directory.CreateDirectory(_logDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    }

    internal Solution Apply(Solution solution, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _unrecoveredProjects.Clear();
        List<CompilerCommand> commands;
        try
        {
            commands = ReadCommands(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or NotSupportedException)
        {
            commands = [];
        }

        foreach (var project in solution.Projects.Where(project => project.Language == LanguageNames.VisualBasic))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (project.FilePath is null || project.ParseOptions is not VisualBasicParseOptions options) continue;

            var recovered = FindConstants(project, commands);
            if (recovered is null) continue;

            var repaired = MergeConstants(recovered, options);
            var updated = solution.GetProject(project.Id)!.WithParseOptions(repaired);
            if (updated.CompilationOptions is VisualBasicCompilationOptions compilation)
                updated = updated.WithCompilationOptions(compilation.WithParseOptions(repaired));
            solution = updated.Solution;
        }

        return solution;
    }

    private VisualBasicParseOptions? FindConstants(Project project, List<CompilerCommand> commands)
    {
        var matches = commands
            .Where(command => PathIdentity.Same(command.ProjectPath, project.FilePath!)
                && project.CompilationOutputInfo.AssemblyPath is not null
                && PathIdentity.Same(command.OutputPath, project.CompilationOutputInfo.AssemblyPath))
            .Select(command => command.Options)
            .Distinct()
            .ToArray();
        if (matches.Length == 1 && matches[0] is not null) return matches[0];

        if (!_unrecoveredProjects.Contains(project.FilePath!, PathIdentity.Comparer))
            _unrecoveredProjects.Add(project.FilePath!);
        return null;
    }

    private List<CompilerCommand> ReadCommands(CancellationToken cancellationToken)
    {
        var commands = new List<CompilerCommand>();
        foreach (var logPath in Directory.EnumerateFiles(_logDirectory, "*.binlog"))
        {
            var contexts = new Dictionary<(int Node, int Project), string>();
            // A dropped record needs no handling here: a project whose Vbc command
            // line is lost is already reported through UnrecoveredProjects.
            var replay = ForwardCompatibleBuildLog.CreateReplay();
            replay.ProjectStarted += (_, started) =>
            {
                if (started.BuildEventContext is null || started.ProjectFile is null) return;
                contexts[(started.BuildEventContext.NodeId, started.BuildEventContext.ProjectContextId)] = started.ProjectFile;
            };
            replay.MessageRaised += (_, message) =>
            {
                if (message is not TaskCommandLineEventArgs command
                    || !string.Equals(command.TaskName, "Vbc", StringComparison.OrdinalIgnoreCase)
                    || command.BuildEventContext is null) return;
                var key = (command.BuildEventContext.NodeId, command.BuildEventContext.ProjectContextId);
                if (!contexts.TryGetValue(key, out var projectPath)) return;
                var parsed = ParseCommand(command.CommandLine, projectPath);
                if (parsed is not null) commands.Add(parsed);
            };
            replay.Replay(logPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return commands;
    }

    private static CompilerCommand? ParseCommand(string commandLine, string projectPath)
    {
        var arguments = CommandLineParser.SplitCommandLineIntoArguments(commandLine, removeHashComments: false);
        var compilerArguments = arguments.Where(argument => argument.StartsWith("/define:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-define:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("/d:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-d:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("/out:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-out:", StringComparison.OrdinalIgnoreCase));
        // The parser requires a source even though this call only reads options.
        // It does not open that file; disabling runtime discovery keeps this
        // validation independent of the SDK's reference assembly layout.
        var parseArguments = compilerArguments.Concat(["/nostdlib", "/vbruntime-", "__BasaltConstants__.vb"]);
        var parsed = VisualBasicCommandLineParser.Default.Parse(
            parseArguments, Path.GetDirectoryName(projectPath)!, sdkDirectory: null);
        if (parsed.OutputFileName is null || parsed.OutputDirectory is null) return null;

        var outputPath = Path.Combine(parsed.OutputDirectory, parsed.OutputFileName);
        // A response file may override these switches. Leave the native options
        // intact unless the complete compiler input has been recovered.
        var hasResponseFile = arguments.Any(argument => argument.StartsWith('@'));
        var options = hasResponseFile || parsed.Errors.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            ? null
            : parsed.ParseOptions;
        return new CompilerCommand(projectPath, outputPath, options);
    }

    private static VisualBasicParseOptions MergeConstants(
        VisualBasicParseOptions recovered, VisualBasicParseOptions original)
    {
        var symbols = recovered.PreprocessorSymbols.ToDictionary(
            symbol => symbol.Key, symbol => symbol.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in original.PreprocessorSymbols)
        {
            if (string.Equals(symbol.Key, "VBC_VER", StringComparison.OrdinalIgnoreCase)
                || string.Equals(symbol.Key, "TARGET", StringComparison.OrdinalIgnoreCase))
                symbols[symbol.Key] = symbol.Value;
        }
        return original.WithPreprocessorSymbols(symbols);
    }

    public void Dispose()
    {
        try { Directory.Delete(_logDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record CompilerCommand(
        string ProjectPath, string OutputPath, VisualBasicParseOptions? Options);
}
