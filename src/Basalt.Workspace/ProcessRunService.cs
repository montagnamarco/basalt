using System.Diagnostics;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using Basalt.Workspace.Projects;

namespace Basalt.Workspace;

/// <summary>Runs the user's application and reports its output.</summary>
public sealed class ProcessRunService : IDisposable
{
    private Process? _process;

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>The arguments passed to the most recent launcher, for tests
    /// that distinguish running the build output from rebuilding it.</summary>
    public IReadOnlyList<string> LastArguments { get; private set; } = [];

    /// <summary>The process the last start created, for the tests.</summary>
    internal ProcessStartInfo? LastStartInfo { get; private set; }

    /// <summary>
    /// Used by <see cref="StartAsync"/> to look where the build wrote, with the
    /// same session the build used.
    /// </summary>
    public WindowsDesktopCompatibilitySession Compatibility { get; set; } = new();

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<int>? Exited;

    internal static LaunchOptions? ReadLegacyLaunchProfile(string projectPath)
    {
        // The CLI reads the standard location itself. Read the older location
        // only when it is the sole source of launch settings.
        var legacyPath = LaunchSettingsLocation.LegacyPathOf(projectPath);
        if (legacyPath is null || !File.Exists(legacyPath) || File.Exists(LaunchSettingsLocation.PathOf(projectPath)))
            return null;

        return DebugLaunchProfile.ForLegacy(projectPath);
    }

    /// <summary>
    /// Starts the project with "dotnet run --no-build" in the project
    /// directory.
    ///
    /// Launching through "dotnet run" rather than "dotnet &lt;dll&gt;" is
    /// deliberate: "dotnet run" applies the project's launchSettings.json
    /// (environment variables, arguments, applicationUrl), read from its
    /// AppDesignerFolder (My Project for Visual Basic), and without it web and
    /// Blazor apps start in Production. The caller builds first, so
    /// "--no-build" keeps run from compiling a second time.
    ///
    /// <paramref name="compatibilityArguments"/> are the MSBuild properties the
    /// build used (<see cref="WindowsDesktopCompatibilitySession.GetArgumentsAsync"/>).
    /// They are passed in, already read, so that starting never waits on the
    /// disk: this method runs on the interface thread.
    ///
    /// <paramref name="environment"/> is added to the program's environment, over what it inherits: how a run
    /// is given the variables of hot reload.
    /// </summary>
    public void Start(string projectPath, string configuration = "Debug",
        IReadOnlyList<string>? compatibilityArguments = null,
        IReadOnlyDictionary<string, string>? environment = null) =>
        Start(ProjectRunCommand.ForSdk(projectPath, configuration, compatibilityArguments ?? []), environment);

    internal void Start(ProjectRunCommand command, IReadOnlyDictionary<string, string>? environment)
    {
        if (IsRunning)
            throw new InvalidOperationException("The application is already running.");

        var startInfo = DotnetProcess.CreateStartInfo(command.WorkingDirectory);
        startInfo.FileName = command.Program;
        LastStartInfo = startInfo;

        // The build put its output in bin/basalt; without the same properties
        // "dotnet run" would look in bin/Debug and find nothing, or a
        // Windows-only framework it cannot run.
        foreach (var argument in command.Arguments) startInfo.ArgumentList.Add(argument);

        LastArguments = [.. startInfo.ArgumentList];

        if (environment is not null)
            foreach (var (name, value) in environment) startInfo.Environment[name] = value;

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Emit(e.Data);
        _process.ErrorDataReceived += (_, e) => Emit(e.Data);
        _process.Exited += (_, _) => Exited?.Invoke(this, _process?.ExitCode ?? -1);

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    /// <summary>
    /// <see cref="Start"/> with the properties of <see cref="Compatibility"/>,
    /// read off the calling thread first.
    /// </summary>
    public async Task StartAsync(string projectPath, string configuration = "Debug", CancellationToken ct = default)
    {
        var arguments = await Compatibility.GetArgumentsAsync(projectPath, ct).ConfigureAwait(false);
        Start(projectPath, configuration, arguments);
    }

    public void Stop()
    {
        if (_process is null || _process.HasExited) return;

        try
        {
            // The whole tree: "dotnet run" starts the application as a child.
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Exited between the check and the call.
        }
    }

    private void Emit(string? line)
    {
        if (line is not null) OutputReceived?.Invoke(this, line);
    }

    public void Dispose()
    {
        Stop();
        _process?.Dispose();
    }
}
