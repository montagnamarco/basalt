using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Checks Visual Basic conditional breakpoints against the real adapter.</summary>
public sealed class ParserBackedBreakpointConditionTests
{
    private const string Program = """
        Namespace CondTarget
            Module Program
                Sub Main()
                    Dim total As Integer = 0
                    For i As Integer = 1 To 5
                        total += i
                    Next
                    Console.WriteLine(total)
                End Sub
            End Module
        End Namespace
        """;

    [Theory]
    [InlineData("Not i < 4", null)]
    [InlineData("(i And 1) = 0 AndAlso i > 2", null)]
    [InlineData("Not i < 4", "!(i < 4)")]
    [InlineData("(i And 1) = 0 AndAlso i > 2", "(i & 1) == 0 && i > 2")]
    public async Task ConditionStopsOnTheFourthPass(string condition, string? directAdapterCondition)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-condition-probe", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var service = directAdapterCondition is null
                ? new NetCoreDebugService(adapter!)
                : new NetCoreDebugService(() => new DirectConditionConnection(adapter!, directAdapterCondition));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new StringBuilder();
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            service.Exited += (_, code) => exited.TrySetResult(code);
            service.OutputReceived += (_, text) =>
            {
                lock (output)
                    output.Append(text);
            };

            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6, Condition: condition)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            var firstEvent = await Task.WhenAny(paused.Task, exited.Task).WaitAsync(timeout.Token);
            string transcript;
            lock (output)
                transcript = output.ToString();

            Assert.True(firstEvent == paused.Task, $"The program exited before stopping for '{condition}'. Output: {transcript}");
            var frame = await paused.Task;
            Assert.Equal(6, frame.Line);
            var locals = await service.GetLocalsAsync(0, timeout.Token);
            Assert.Equal("4", locals.Single(variable => variable.Name == "i").Value);
            Assert.Equal("6", locals.Single(variable => variable.Name == "total").Value);
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    /// <summary>Sends a C# condition directly to the real adapter for a backend control measurement.</summary>
    private sealed class DirectConditionConnection : IDapConnection
    {
        private readonly DapClient _client;
        private readonly string _condition;

        public DirectConditionConnection(string adapter, string condition)
        {
            _client = new DapClient(adapter);
            _condition = condition;
            _client.EventReceived += (_, dapEvent) => EventReceived?.Invoke(this, dapEvent);
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool IsRunning => _client.IsRunning;
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            if (command == "setBreakpoints" && arguments?["breakpoints"] is JsonArray breakpoints)
            {
                foreach (var breakpoint in breakpoints.OfType<JsonObject>())
                    breakpoint["condition"] = _condition;
            }

            return _client.SendAsync(command, arguments, ct);
        }

        public void Send(string command, JsonObject? arguments = null) => _client.Send(command, arguments);
        public void Dispose() => _client.Dispose();
    }
}
