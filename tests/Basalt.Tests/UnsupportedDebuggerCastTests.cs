using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Unsupported runtime casts must not silently evaluate as their operands.</summary>
public sealed class UnsupportedDebuggerCastTests
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim boxed As Object = "hello"
                Console.WriteLine(boxed)
            End Sub
        End Module
        """;

    [Theory]
    [InlineData("DirectCast(boxed, String)", false)]
    [InlineData("DirectCast(boxed, Integer)", false)]
    [InlineData("DirectCast(boxed, String)", true)]
    [InlineData("DirectCast(boxed, Integer)", true)]
    public async Task UnsupportedDirectCastIsRefusedWithoutAdapterEvaluation(string expression, bool immediate)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-unsupported-cast", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var connection = new CountingConnection(adapter!);
            using var service = new NetCoreDebugService(() => connection);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(4, (await paused.Task.WaitAsync(timeout.Token)).Line);

            Assert.Equal("\"hello\"", await service.EvaluateAsync("boxed", 0, timeout.Token));
            var before = connection.EvaluateCount;
            if (immediate)
            {
                var answer = await service.EvaluateReplAsync(expression, isExpression: true, 0, timeout.Token);
                Assert.False(answer.Succeeded, $"Unsupported cast succeeded: {answer.Text}");
            }
            else
            {
                var answer = await service.EvaluateAsync(expression, 0, timeout.Token);
                Assert.Null(answer);
            }

            Assert.Equal(before, connection.EvaluateCount);
            Assert.Equal("\"hello\"", await service.EvaluateAsync("boxed", 0, timeout.Token));
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private sealed class CountingConnection : IDapConnection
    {
        private readonly DapClient _client;
        private int _evaluateCount;

        public CountingConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += (_, dapEvent) => EventReceived?.Invoke(this, dapEvent);
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool IsRunning => _client.IsRunning;
        public int EvaluateCount => Volatile.Read(ref _evaluateCount);
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            Count(command);
            return _client.SendAsync(command, arguments, ct);
        }

        public void Send(string command, JsonObject? arguments = null)
        {
            Count(command);
            _client.Send(command, arguments);
        }

        private void Count(string command)
        {
            if (command == "evaluate")
                Interlocked.Increment(ref _evaluateCount);
        }

        public void Dispose() => _client.Dispose();
    }
}
