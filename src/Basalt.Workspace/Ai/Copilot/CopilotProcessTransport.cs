using System.Diagnostics;
using System.Text;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>
/// A language server started as a child process and talked to over its
/// standard streams. Disposing it ends the process and every process it started.
/// </summary>
public sealed class CopilotProcessTransport : ICopilotTransport
{
    private const int StandardErrorKeptLines = 40;

    private readonly Process _process;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _standardErrorTail = new();
    private readonly Lock _tailGate = new();

    /// <param name="executablePath">The program, started directly: no shell sees its arguments.</param>
    /// <param name="arguments">Its arguments, such as <c>--stdio</c>.</param>
    /// <param name="workingDirectory">Where it runs; the process's own folder when null.</param>
    public CopilotProcessTransport(string executablePath, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        if (workingDirectory is not null) startInfo.WorkingDirectory = workingDirectory;

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.Exited += (_, _) => _exited.TrySetResult();
        _process.ErrorDataReceived += (_, e) => KeepStandardError(e.Data);

        _process.Start();
        ProcessId = _process.Id;
        _process.BeginErrorReadLine();
    }

    /// <summary>The process id, for tests that check the tree is gone.</summary>
    public int ProcessId { get; }

    public Stream ReadFromServer => _process.StandardOutput.BaseStream;

    public Stream WriteToServer => _process.StandardInput.BaseStream;

    public Task Exited => _exited.Task;

    /// <summary>
    /// The last lines the server wrote to its error stream. The stream must be
    /// drained or the server blocks when its pipe fills; the tail is what is
    /// worth showing when it dies.
    /// </summary>
    public string StandardErrorTail
    {
        get
        {
            lock (_tailGate) return string.Join('\n', _standardErrorTail);
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or not ours to kill any longer.
        }

        _process.Dispose();
        _exited.TrySetResult();
    }

    private void KeepStandardError(string? line)
    {
        if (line is null) return;

        lock (_tailGate)
        {
            _standardErrorTail.Enqueue(line);

            if (_standardErrorTail.Count > StandardErrorKeptLines) _standardErrorTail.Dequeue();
        }
    }
}
