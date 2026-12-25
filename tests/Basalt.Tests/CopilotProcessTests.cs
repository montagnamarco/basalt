using System.Diagnostics;
using Basalt.Workspace.Ai.Copilot;

namespace Basalt.Tests;

/// <summary>
/// The real process behind the transport: it must not outlive the IDE's
/// interest in it, nor leave helpers it started running.
/// </summary>
public class CopilotProcessTests
{
    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);

            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> GoneWithinAsync(int processId, TimeSpan limit)
    {
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < limit)
        {
            if (!IsRunning(processId)) return true;

            await Task.Delay(50);
        }

        return !IsRunning(processId);
    }

    [Fact]
    public async Task DisposingEndsTheProcessAndTheHelperItStarted()
    {
        if (OperatingSystem.IsWindows()) return;

        // A shell that starts a long sleep of its own, reports its id, and waits for it.
        var transport = new CopilotProcessTransport("/bin/sh", ["-c", "sleep 300 & echo $!; wait"]);
        var shellId = transport.ProcessId;

        using var reader = new StreamReader(transport.ReadFromServer);

        var helperId = int.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);

        Assert.True(IsRunning(shellId));
        Assert.True(IsRunning(helperId));

        transport.Dispose();

        Assert.True(await GoneWithinAsync(shellId, TimeSpan.FromSeconds(10)), "The shell is still running.");
        Assert.True(await GoneWithinAsync(helperId, TimeSpan.FromSeconds(10)), "The helper it started is still running.");
        Assert.True(transport.Exited.IsCompleted);
    }

    [Fact]
    public async Task ADyingProcessCompletesExitedAndKeepsItsLastWords()
    {
        if (OperatingSystem.IsWindows()) return;

        using var transport = new CopilotProcessTransport("/bin/sh", ["-c", "echo goodbye 1>&2; exit 3"]);

        await transport.Exited.WaitAsync(TimeSpan.FromSeconds(10));

        // The error stream is drained on its own thread: give it a moment to deliver the last line.
        for (var attempt = 0; attempt < 100 && !transport.StandardErrorTail.Contains("goodbye", StringComparison.Ordinal); attempt++)
            await Task.Delay(20);

        Assert.Contains("goodbye", transport.StandardErrorTail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheClientTalksToARealProcessOverItsStandardStreams()
    {
        if (OperatingSystem.IsWindows()) return;

        // A shell that answers one frame with a fixed result: enough to prove the streams line up with the framing.
        var reply = """{"jsonrpc":"2.0","id":1,"result":{"capabilities":{}}}""";
        var script = $"cat > /dev/null & printf 'Content-Length: {reply.Length}\\r\\n\\r\\n%s' '{reply}'; sleep 5";

        using var transport = new CopilotProcessTransport("/bin/sh", ["-c", script]);
        using var client = new CopilotLanguageServer(
            transport, CopilotClientInfo.ForBasalt("1.0"), null, _ => false);

        // initialize gets the canned answer; the later notifications go into the void.
        await client.InitializeAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
