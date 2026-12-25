using System.Diagnostics;
using System.Text;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>The two ends of a conversation with an agent, as streams, so tests can stand in for a program.</summary>
internal interface IAgentTransport : IAsyncDisposable
{
    /// <summary>What the agent writes.</summary>
    Stream Output { get; }

    /// <summary>What the agent reads. Closing it asks the agent to finish.</summary>
    Stream Input { get; }

    /// <summary>What the agent says about itself, or null when it has no such channel.</summary>
    Stream? Error { get; }

    /// <summary>Completes when the agent is gone, with its exit code when that is known.</summary>
    Task<int?> Exited { get; }
}

/// <param name="Environment">Variables to set; with <paramref name="ReplaceEnvironment"/> they are the only ones the program gets.</param>
internal sealed record AgentLaunch(
    string Program,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    bool ReplaceEnvironment = false);

/// <summary>Streams that belong to something else, such as a fake agent in a test.</summary>
internal sealed class StreamAgentTransport(Stream output, Stream input, Stream? error = null) : IAgentTransport
{
    private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Stream Output { get; } = output;

    public Stream Input { get; } = input;

    public Stream? Error { get; } = error;

    public Task<int?> Exited => _exited.Task;

    public async ValueTask DisposeAsync()
    {
        await Input.DisposeAsync().ConfigureAwait(false);
        _exited.TrySetResult(null);
    }
}

/// <summary>A child process with redirected standard streams.</summary>
internal sealed class ProcessAgentTransport : IAgentTransport
{
    /// <summary>How long a program gets to leave on its own once its input is closed.</summary>
    private static readonly TimeSpan GracePeriod = TimeSpan.FromMilliseconds(1500);

    private readonly Process _process;
    private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    private ProcessAgentTransport(Process process)
    {
        _process = process;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _exited.TrySetResult(SafeExitCode(process));

        if (process.HasExited) _exited.TrySetResult(SafeExitCode(process));
    }

    public Stream Output => _process.StandardOutput.BaseStream;

    public Stream Input => _process.StandardInput.BaseStream;

    public Stream? Error => _process.StandardError.BaseStream;

    public Task<int?> Exited => _exited.Task;

    public int ProcessId => _process.Id;

    /// <summary>Starts the program; throws when it cannot be started, with the system's own reason.</summary>
    public static ProcessAgentTransport Start(AgentLaunch launch)
    {
        var command = AgentCommandLine.Resolve(launch.Program, launch.Arguments);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            WorkingDirectory = launch.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8
        };

        if (command.RawArguments is { } raw)
        {
            startInfo.Arguments = raw;
        }
        else
        {
            foreach (var argument in command.Arguments) startInfo.ArgumentList.Add(argument);
        }

        if (launch.ReplaceEnvironment) startInfo.Environment.Clear();

        foreach (var (name, value) in launch.Environment) startInfo.Environment[name] = value;

        var process = new Process { StartInfo = startInfo };

        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return new ProcessAgentTransport(process);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            await Input.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The program had already closed its end.
        }

        try
        {
            using var grace = new CancellationTokenSource(GracePeriod);
            await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree();
        }
        catch (InvalidOperationException)
        {
            // Never started or already gone.
        }

        _process.Dispose();
    }

    /// <summary>Everything the program started, not only the program: a tool it ran would otherwise outlive the panel.</summary>
    private void KillTree()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone between the check and the kill.
        }
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
