using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Reports exploratory responses from a real adapter without asserting unknown capabilities.</summary>
public sealed class DebuggerCapabilityReportTests(ITestOutputHelper output)
{
    private const string Program = """
        Imports System.Threading
        Module Program
            Sub Main()
                Dim total As Integer = 6
                Dim missing As Object = Nothing
                Dim boxed As Object = "hello"
                Dim [Class] As Integer = 9
                Dim holder As New Lookup()
                Using ready As New ManualResetEventSlim(False), release As New ManualResetEventSlim(False)
                    Dim worker As New Thread(Sub()
                                                 ready.Set()
                                                 release.Wait()
                                             End Sub) With {.Name = "BasaltProbeWorker"}
                    worker.Start()
                    ready.Wait()
                    Console.WriteLine(total + [Class] + holder(1) + boxed.ToString().Length)
                    release.Set()
                    worker.Join()
                End Using
            End Sub
        End Module
        Class Lookup
            Default Public ReadOnly Property Item(index As Integer) As Integer
                Get
                    Return index + 40
                End Get
            End Property
        End Class
        """;

    [Fact]
    public async Task ReportsAdapterRequestsAndVisualBasicExpressions()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("BASALT_DEBUGGER_CAPABILITY_REPORT") != "1",
            "Set BASALT_DEBUGGER_CAPABILITY_REPORT=1 to run the exploratory report.");
        await RunAsync(verifyCapabilities: false);
    }

    [Fact]
    public async Task ReadsBothThreadStacksAndMutatesAnOrdinaryLocal()
    {
        await RunAsync(verifyCapabilities: true);
    }

    private async Task RunAsync(bool verifyCapabilities)
    {
        var adapterPath = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapterPath is null, "netcoredbg is not installed.");

        var root = NetCoreDebugService.ResolvePath(
            Path.Combine(Path.GetTempPath(), "basalt-capability-report", Guid.NewGuid().ToString("N")));

        try
        {
            var framework = $"net{Environment.Version.Major}.0";
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program, framework);
            using var client = new DapClient(adapterPath!);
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

            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 16)], timeout.Token);
            await service.LaunchAsync(assembly, root, ct: timeout.Token);
            var frame = await paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(16, frame.Line);
            var threadId = await stoppedThread.Task.WaitAsync(timeout.Token);

            if (!verifyCapabilities)
                await ReportExpressionsAsync(service, timeout.Token);

            await ReportAdapterRequestsAsync(client, service, source, threadId, verifyCapabilities, timeout.Token);

            var context = Assert.IsType<DebugStopContext>(frame.StopContext);
            await service.ContinueAsync(timeout.Token);
            Assert.Empty(await service.GetStoppedThreadsAsync(context, timeout.Token));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task ReportExpressionsAsync(NetCoreDebugService service, CancellationToken cancellationToken)
    {
        string[] expressions =
        [
            "missing Is Nothing",
            "DirectCast(boxed, String)",
            "TypeOf boxed Is String",
            "holder(1)",
            "[Class]"
        ];

        foreach (var expression in expressions)
        {
            var value = await service.EvaluateAsync(expression, 0, cancellationToken);
            output.WriteLine($"VB {expression}: {value ?? "<unavailable>"}");
        }
    }

    private async Task ReportAdapterRequestsAsync(
        DapClient client, NetCoreDebugService service, string source, int threadId, bool verifyCapabilities,
        CancellationToken cancellationToken)
    {
        var threads = await client.SendAsync("threads", new JsonObject(), cancellationToken);
        output.WriteLine("threads: " + threads.ToJsonString());
        Assert.True(threads["success"]?.GetValue<bool>(), "The threads request failed.");
        var threadList = threads["body"]?["threads"] as JsonArray;
        Assert.NotNull(threadList);
        Assert.True(threadList.Count >= 2, "The running worker and stopped main thread were not both listed.");
        Assert.Contains(threadList.OfType<JsonObject>(), thread => thread["id"]?.GetValue<int>() == threadId);
        var worker = Assert.Single(threadList.OfType<JsonObject>(),
            thread => thread["name"]?.GetValue<string>() == "BasaltProbeWorker");
        var workerId = worker["id"]!.GetValue<int>();
        Assert.NotEqual(threadId, workerId);

        var context = Assert.IsType<DebugStopContext>(service.CurrentStopContext);
        var availableThreads = await service.GetStoppedThreadsAsync(context, cancellationToken);
        Assert.Contains(availableThreads, thread => thread.Id == threadId);
        Assert.Contains(availableThreads, thread => thread.Id == workerId && thread.Name == "BasaltProbeWorker");

        var workerFrames = await service.GetThreadCallStackAsync(workerId, cancellationToken);
        Assert.Contains(workerFrames, frame =>
            frame.FilePath is { } path
            && Basalt.Workspace.PathIdentity.Same(source, path)
            && frame.Line == 12);

        var activeFrames = await service.GetCallStackAsync(cancellationToken);
        Assert.Equal(16, activeFrames[0].Line);

        var stack = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = threadId }, cancellationToken);
        var frameId = stack["body"]?["stackFrames"]?[0]?["id"]?.GetValue<int>();
        Assert.NotNull(frameId);
        var scopes = await client.SendAsync("scopes", new JsonObject { ["frameId"] = frameId }, cancellationToken);
        var scopeList = scopes["body"]?["scopes"] as JsonArray;
        Assert.NotNull(scopeList);

        foreach (var scope in scopeList.OfType<JsonObject>())
        {
            var reference = scope["variablesReference"]?.GetValue<int>() ?? 0;
            var variables = await client.SendAsync("variables", new JsonObject { ["variablesReference"] = reference }, cancellationToken);
            var entries = variables["body"]?["variables"] as JsonArray;
            if (entries is null || !entries.OfType<JsonObject>().Any(entry => entry["name"]?.GetValue<string>() == "total"))
                continue;

            await ReportMutationsAsync(client, frameId.Value, reference, verifyCapabilities, cancellationToken);
            return;
        }

        Assert.Fail("The stopped frame did not expose the total local.");
    }

    private async Task ReportMutationsAsync(
        DapClient client, int frameId, int reference, bool verifyCapabilities, CancellationToken cancellationToken)
    {
        var setVariable = await SendReportRequestAsync(client, "setVariable", new JsonObject
        {
            ["variablesReference"] = reference,
            ["name"] = "total",
            ["value"] = "17"
        }, cancellationToken);
        output.WriteLine("setVariable: " + (setVariable?.ToJsonString() ?? "<timeout>"));
        var afterSetVariable = await ReportTotalAsync(client, frameId, cancellationToken);
        if (verifyCapabilities)
        {
            Assert.True(setVariable?["success"]?.GetValue<bool>(), "setVariable was refused or timed out.");
            Assert.Equal("17", afterSetVariable);
        }

        var setExpression = await SendReportRequestAsync(client, "setExpression", new JsonObject
        {
            ["frameId"] = frameId,
            ["expression"] = "total",
            ["value"] = "23"
        }, cancellationToken);
        output.WriteLine("setExpression: " + (setExpression?.ToJsonString() ?? "<timeout>"));
        var afterSetExpression = await ReportTotalAsync(client, frameId, cancellationToken);
        if (verifyCapabilities)
        {
            Assert.True(setExpression?["success"]?.GetValue<bool>(), "setExpression was refused or timed out.");
            Assert.Equal("23", afterSetExpression);
        }
    }

    private static async Task<JsonObject?> SendReportRequestAsync(
        DapClient client, string command, JsonObject arguments, CancellationToken cancellationToken)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            return await client.SendAsync(command, arguments, requestTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<string?> ReportTotalAsync(DapClient client, int frameId, CancellationToken cancellationToken)
    {
        var value = await client.SendAsync("evaluate", new JsonObject
        {
            ["frameId"] = frameId,
            ["expression"] = "total",
            ["context"] = "watch"
        }, cancellationToken);
        output.WriteLine("total after mutation: " + value.ToJsonString());
        return value["body"]?["result"]?.GetValue<string>();
    }
}
