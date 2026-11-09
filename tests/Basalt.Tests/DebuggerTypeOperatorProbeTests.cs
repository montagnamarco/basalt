using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Reports real adapter type operations separately from Basalt's VB translation.</summary>
public sealed class DebuggerTypeOperatorProbeTests(ITestOutputHelper output)
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim boxed As Object = "hello"
                Dim missing As Object = Nothing
                Console.WriteLine(boxed.ToString() & If(missing Is Nothing, "", "present"))
            End Sub
        End Module
        """;

    [Fact]
    public async Task ReportsTypeChecksAndCasts()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("BASALT_DEBUGGER_CAPABILITY_REPORT") != "1",
            "Set BASALT_DEBUGGER_CAPABILITY_REPORT=1 to run the exploratory report.");
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-debug-type-probe", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var client = new DapClient(adapter!);
            using var service = new NetCoreDebugService(() => client);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var stoppedThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventReceived += (_, dapEvent) =>
            {
                if (dapEvent.Name == "stopped" && dapEvent.Body?["threadId"]?.GetValue<int>() is { } threadId)
                    stoppedThread.TrySetResult(threadId);
            };
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 5)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(5, (await paused.Task.WaitAsync(timeout.Token)).Line);
            var thread = await stoppedThread.Task.WaitAsync(timeout.Token);

            var trace = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = thread }, timeout.Token);
            var frameId = trace["body"]?["stackFrames"]?[0]?["id"]?.GetValue<int>();
            Assert.NotNull(frameId);
            await ReportAdapterExpressionsAsync(client, frameId.Value, timeout.Token);
            await ReportVisualBasicExpressionsAsync(service, timeout.Token);
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private async Task ReportAdapterExpressionsAsync(DapClient client, int frameId, CancellationToken cancellationToken)
    {
        string[] expressions =
        [
            "boxed is System.String",
            "boxed is System.Int32",
            "missing is System.String",
            "boxed as System.String",
            "(System.String)boxed",
            "boxed.GetType().FullName",
            "System.Type.GetType(\"System.String\").IsInstanceOfType(boxed)"
        ];

        foreach (var expression in expressions)
        {
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var response = await client.SendAsync("evaluate", new JsonObject
                {
                    ["frameId"] = frameId,
                    ["expression"] = expression,
                    ["context"] = "watch"
                }, requestTimeout.Token);
                output.WriteLine($"DAP {expression}: {response.ToJsonString()}");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                output.WriteLine($"DAP {expression}: <timeout>");
            }
        }
    }

    private async Task ReportVisualBasicExpressionsAsync(NetCoreDebugService service, CancellationToken cancellationToken)
    {
        string[] expressions =
        [
            "TypeOf boxed Is String",
            "TypeOf boxed Is Integer",
            "TypeOf missing Is String",
            "TryCast(boxed, String)",
            "TryCast(boxed, System.Text.StringBuilder)",
            "DirectCast(boxed, String)"
        ];

        foreach (var expression in expressions)
        {
            var value = await service.EvaluateAsync(expression, 0, cancellationToken);
            output.WriteLine($"VB {expression}: {value ?? "<unavailable>"}");
        }
    }
}
