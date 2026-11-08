using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Tests assignment lifetimes against a real adapter with delayed replies.</summary>
public sealed class ImmediateAssignmentLifetimeTests
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim total As Integer = 6
                Console.WriteLine("value=" & total)
            End Sub
        End Module
        """;

    [Theory]
    [InlineData("setVariable")]
    [InlineData("readback")]
    public async Task CancelAfterWriteDoesNotLetContinuePassUntilReadback(string heldReply)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        using var target = await Target.StartAsync(adapter!);
        target.Connection.HoldNext(heldReply);
        using var caller = new CancellationTokenSource();

        var assignment = target.Service.EvaluateReplAtStopAsync("total = 17", false, 0, target.Context, caller.Token);
        await target.Connection.HeldResponse.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var continuation = target.Service.ContinueAsync();
        await caller.CancelAsync();
        await Task.Delay(150);

        Assert.False(assignment.IsCompleted, "Caller cancellation released a dispatched write.");
        Assert.False(continuation.IsCompleted, "Continue passed the unfinished write.");
        Assert.Equal(0, target.Connection.ContinueCount);

        target.Connection.Release();
        var answer = await assignment.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(answer.Succeeded, answer.Text);
        await continuation.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, await target.Exited.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("value=17", target.Output);
    }

    [Fact]
    public async Task OldStopCannotWriteAfterRestartWhileScopesReplyIsHeld()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        using var target = await Target.StartAsync(adapter!);
        var oldConnection = target.Connection;
        oldConnection.HoldNext("scopes");
        var assignment = target.Service.EvaluateReplAtStopAsync("total = 17", false, 0, target.Context);
        await oldConnection.HeldResponse.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await target.Service.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await target.RestartAsync();
        oldConnection.Release();
        var answer = await assignment.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(answer.Succeeded);
        Assert.Equal(0, oldConnection.SetVariableCount);
        Assert.Equal(0, target.Connection.SetVariableCount);
        Assert.Equal("6", await target.Service.EvaluateAsync("total", 0));
        var invalidFrame = await target.Service.EvaluateReplAtStopAsync("total = 23", false, 99, target.Context);
        Assert.False(invalidFrame.Succeeded);
        var copiedContext = target.Context with { };
        var copied = await target.Service.EvaluateReplAtStopAsync("total = 23", false, 0, copiedContext);
        Assert.False(copied.Succeeded);
        var reused = await target.Service.EvaluateReplAtStopAsync("total = 23", false, 0, target.OldContext!);
        Assert.False(reused.Succeeded);
        Assert.Equal(0, target.Connection.SetVariableCount);
        Assert.Equal("6", await target.Service.EvaluateAsync("total", 0));
    }

    [Theory]
    [InlineData("setVariable")]
    [InlineData("readback")]
    public async Task UnansweredWriteStopsSessionBeforeQueuedContinue(string heldReply)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        using var target = await Target.StartAsync(adapter!);
        target.Service.AssignmentTimeout = TimeSpan.FromMilliseconds(500);
        target.Connection.HoldNext(heldReply);

        var assignment = target.Service.EvaluateReplAtStopAsync("total = 17", false, 0, target.Context);
        await target.Connection.HeldResponse.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var continuation = target.Service.ContinueAsync();
        var answer = await assignment.WaitAsync(TimeSpan.FromSeconds(20));
        await continuation.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(answer.Succeeded);
        Assert.False(target.Service.IsRunning);
        Assert.Equal(0, target.Connection.ContinueCount);
    }

    private sealed class Target : IDisposable
    {
        private readonly string _adapter;
        private readonly string _root;
        private readonly string _source;
        private readonly string _assembly;
        private readonly StringBuilder _output = new();
        private TaskCompletionSource<StackFrame> _paused = NewCompletion<StackFrame>();

        private Target(string adapter, string root, string source, string assembly)
        {
            _adapter = adapter;
            _root = root;
            _source = source;
            _assembly = assembly;
            Service = new NetCoreDebugService(CreateConnection);
            Service.Paused += (_, frame) => _paused.TrySetResult(frame);
            Service.Exited += (_, code) => Exited.TrySetResult(code);
            Service.OutputReceived += (_, text) =>
            {
                lock (_output)
                    _output.Append(text);
            };
        }

        public NetCoreDebugService Service { get; }
        public DelayedConnection Connection { get; private set; } = null!;
        public DebugStopContext Context { get; private set; } = null!;
        public DebugStopContext? OldContext { get; private set; }
        public TaskCompletionSource<int> Exited { get; } = NewCompletion<int>();
        public string Output
        {
            get
            {
                lock (_output)
                    return _output.ToString();
            }
        }

        public static async Task<Target> StartAsync(string adapter)
        {
            var root = NetCoreDebugService.ResolvePath(Path.Combine(
                Path.GetTempPath(), "basalt-assignment-lifetime", Guid.NewGuid().ToString("N")));
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            var target = new Target(adapter, root, source, assembly);

            try
            {
                await target.Service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)]);
                await target.LaunchAsync();
                return target;
            }
            catch
            {
                target.Dispose();
                throw;
            }
        }

        public async Task RestartAsync()
        {
            OldContext = Context;
            _paused = NewCompletion<StackFrame>();
            await LaunchAsync();
        }

        private async Task LaunchAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Service.LaunchAsync(_assembly, _root, timeout.Token);
            var frame = await _paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(4, frame.Line);
            Context = Assert.IsType<DebugStopContext>(frame.StopContext);
        }

        private IDapConnection CreateConnection()
        {
            Connection = new DelayedConnection(_adapter);
            return Connection;
        }

        public void Dispose()
        {
            Service.Dispose();
            WindowsDesktopSamples.DeleteQuietly(_root);
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class DelayedConnection : IDapConnection
    {
        private readonly DapClient _client;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _heldCommand;
        private int _continueCount;
        private int _setVariableCount;

        public DelayedConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += (_, dapEvent) => EventReceived?.Invoke(this, dapEvent);
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool IsRunning => _client.IsRunning;
        public int ContinueCount => Volatile.Read(ref _continueCount);
        public int SetVariableCount => Volatile.Read(ref _setVariableCount);
        public TaskCompletionSource HeldResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public void HoldNext(string command) => _heldCommand = command;
        public void Release() => _release.TrySetResult();

        public async Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            if (command == "continue")
                Interlocked.Increment(ref _continueCount);
            if (command == "setVariable")
                Interlocked.Increment(ref _setVariableCount);

            var response = await _client.SendAsync(command, arguments, ct);
            var heldCommand = Volatile.Read(ref _heldCommand);
            var isHeldReply = command == heldCommand
                || heldCommand == "readback" && command == "variables" && SetVariableCount > 0;
            if (isHeldReply && Interlocked.CompareExchange(ref _heldCommand, null, heldCommand) == heldCommand)
            {
                HeldResponse.TrySetResult();
                await _release.Task.WaitAsync(ct);
            }

            return response;
        }

        public void Send(string command, JsonObject? arguments = null) => _client.Send(command, arguments);
        public void Dispose() => _client.Dispose();
    }
}
