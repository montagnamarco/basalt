using System.Text;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

public sealed class ImmediateLocalAssignmentTests
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim total As Integer = 6
                Dim name As String = "before"
                Dim enabled As Boolean = False
                Console.WriteLine(total)
                Console.WriteLine(name)
                Console.WriteLine(enabled)
            End Sub
        End Module
        """;

    [Theory]
    [InlineData("TOTAL = 17", "total", "17", "17")]
    [InlineData("name = \"Ada\"", "name", "\"Ada\"", "Ada")]
    [InlineData("enabled = True", "enabled", "True", "True")]
    public async Task ALocalAssignmentChangesTheRealPausedProgram(
        string assignment, string expression, string expectedValue, string expectedOutput)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-immediate-assignment", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var service = new NetCoreDebugService(adapter!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new StringBuilder();
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            service.Exited += (_, code) => exited.TrySetResult(code);
            service.OutputReceived += (_, text) =>
            {
                lock (output) output.Append(text);
            };

            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            var frame = await paused.Task.WaitAsync(timeout.Token);
            var context = Assert.IsType<DebugStopContext>(frame.StopContext);

            var answer = await service.EvaluateReplAtStopAsync(
                assignment, isExpression: false, frameIndex: 0, context, timeout.Token);

            Assert.True(answer.Succeeded, answer.Text);
            Assert.Equal(expectedValue, await service.EvaluateAsync(expression, 0, timeout.Token));
            await service.ContinueAsync(timeout.Token);
            Assert.Equal(0, await exited.Task.WaitAsync(timeout.Token));
            string transcript;
            lock (output) transcript = output.ToString();
            Assert.Contains(expectedOutput, transcript.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }
}
