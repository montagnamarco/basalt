using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Numeric watch evaluation cannot publish a value from a stop that has ended.</summary>
public sealed class VbNumericEvaluationLifetimeTests
{
    [Theory]
    [InlineData("variables")]
    [InlineData("evaluate")]
    public async Task StopWhileARealAdapterReplyIsHeldDiscardsTheOldResult(string heldCommand)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-lifetime", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Console.WriteLine(flag)
                End Sub
            End Module
            """;
        DelayedConnection? connection = null;
        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(() => connection = new DelayedConnection(adapter!));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(4, (await paused.Task.WaitAsync(timeout.Token)).Line);
            Assert.NotNull(connection);
            connection.HoldNext(heldCommand);

            var watch = service.EvaluateAsync("CInt(flag)", 0, timeout.Token);
            try
            {
                await connection.HeldResponse.Task.WaitAsync(timeout.Token);
                await service.StopAsync(timeout.Token);
                connection.Release();

                Assert.Null(await watch.WaitAsync(timeout.Token));
                Assert.Equal(heldCommand == "variables" ? 0 : 1, connection.EvaluateCount);
            }
            finally
            {
                connection.Release();
                await watch.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            connection?.Release();
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task StopBeforeDispatchPreventsARealAdapterEvaluateRequest()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-dispatch", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Console.WriteLine(flag)
                End Sub
            End Module
            """;
        DelayedConnection? connection = null;
        var beforeDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(() => connection = new DelayedConnection(adapter!));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(4, (await paused.Task.WaitAsync(timeout.Token)).Line);
            service.BeforeWatchDispatchForTests = async () =>
            {
                beforeDispatch.TrySetResult();
                await release.Task;
            };

            var watch = service.EvaluateAsync("CInt(flag)", 0, timeout.Token);
            try
            {
                await beforeDispatch.Task.WaitAsync(timeout.Token);
                await service.StopAsync(timeout.Token);
                release.TrySetResult();

                Assert.Null(await watch.WaitAsync(timeout.Token));
                Assert.NotNull(connection);
                Assert.Equal(0, connection.EvaluateCount);
            }
            finally
            {
                release.TrySetResult();
                await watch.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            release.TrySetResult();
            connection?.Release();
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task ImmediateAssignmentWaitsForATypeDependentNumericWatch()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-mutation", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Console.WriteLine(flag)
                End Sub
            End Module
            """;
        var beforeDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(adapter!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            var frame = await paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(4, frame.Line);
            var context = Assert.IsType<DebugStopContext>(frame.StopContext);
            service.BeforeWatchDispatchForTests = async () =>
            {
                beforeDispatch.TrySetResult();
                await release.Task;
            };

            var watch = service.EvaluateAsync("CInt(flag)", 0, timeout.Token);
            Task<ReplEvaluation>? assignment = null;
            try
            {
                await beforeDispatch.Task.WaitAsync(timeout.Token);
                assignment = service.EvaluateReplAtStopAsync("flag = False", false, 0, context, timeout.Token);
                await Task.WhenAny(assignment, Task.Delay(300, timeout.Token));
                Assert.False(assignment.IsCompleted, "The assignment overtook the numeric watch.");

                release.TrySetResult();
                Assert.Equal("-1", await watch.WaitAsync(timeout.Token));
                var result = await assignment.WaitAsync(timeout.Token);
                Assert.True(result.Succeeded, result.Text);
                Assert.Equal("False", await service.EvaluateAsync("flag", 0, timeout.Token));
            }
            finally
            {
                release.TrySetResult();
                await watch.WaitAsync(timeout.Token);
                if (assignment is not null)
                    await assignment.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            release.TrySetResult();
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Theory]
    [InlineData("variables")]
    [InlineData("evaluate")]
    public async Task ContinueWaitsForTheTypeDependentWatchToFinish(string heldCommand)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-continue", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Console.WriteLine(flag)
                End Sub
            End Module
            """;
        DelayedConnection? connection = null;
        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(() => connection = new DelayedConnection(adapter!));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(4, (await paused.Task.WaitAsync(timeout.Token)).Line);
            Assert.NotNull(connection);
            connection.HoldNext(heldCommand);

            var watch = service.EvaluateAsync("CInt(flag)", 0, timeout.Token);
            Task? continuation = null;
            try
            {
                await connection.HeldResponse.Task.WaitAsync(timeout.Token);
                continuation = service.ContinueAsync(timeout.Token);
                await Task.WhenAny(continuation, Task.Delay(300, timeout.Token));
                Assert.False(continuation.IsCompleted, "Continue overtook the numeric watch.");

                connection.Release();
                Assert.Equal("-1", await watch.WaitAsync(timeout.Token));
                await continuation.WaitAsync(timeout.Token);
            }
            finally
            {
                connection.Release();
                await watch.WaitAsync(timeout.Token);
                if (continuation is not null)
                    await continuation.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            connection?.Release();
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Theory]
    [InlineData("variables", false)]
    [InlineData("evaluate", true)]
    public async Task AnUnansweredNumericWatchReleasesTheGateAndStopsOnlyAfterDispatch(
        string heldCommand, bool stopsSession)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-timeout", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Console.WriteLine(flag)
                End Sub
            End Module
            """;
        DelayedConnection? connection = null;
        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(() => connection = new DelayedConnection(adapter!));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 4)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(4, (await paused.Task.WaitAsync(timeout.Token)).Line);
            Assert.NotNull(connection);
            service.NumericWatchTimeout = TimeSpan.FromSeconds(2);
            connection.HoldNext(heldCommand);

            using var caller = new CancellationTokenSource();
            var watch = service.EvaluateAsync("CInt(flag)", 0, caller.Token);
            try
            {
                await connection.HeldResponse.Task.WaitAsync(timeout.Token);
                await caller.CancelAsync();
                var continuation = service.ContinueAsync(timeout.Token);
                if (stopsSession)
                {
                    await Task.Delay(100, timeout.Token);
                    Assert.False(watch.IsCompleted, "Caller cancellation released a dispatched evaluation.");
                }

                if (stopsSession)
                    Assert.Null(await watch.WaitAsync(timeout.Token));
                else
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
                await continuation.WaitAsync(timeout.Token);

                Assert.Equal(stopsSession ? 0 : 1, connection.ContinueCount);
                if (stopsSession)
                    Assert.False(service.IsRunning);
            }
            finally
            {
                connection.Release();
                if (!watch.IsCanceled)
                    await watch.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            connection?.Release();
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private sealed class DelayedConnection : IDapConnection
    {
        private readonly DapClient _client;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _heldCommand;
        private int _evaluateCount;
        private int _continueCount;

        public DelayedConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += (_, dapEvent) => EventReceived?.Invoke(this, dapEvent);
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool IsRunning => _client.IsRunning;
        public int EvaluateCount => Volatile.Read(ref _evaluateCount);
        public int ContinueCount => Volatile.Read(ref _continueCount);
        public TaskCompletionSource HeldResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public void HoldNext(string command) => _heldCommand = command;
        public void Release() => _release.TrySetResult();

        public async Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            if (command == "evaluate")
                Interlocked.Increment(ref _evaluateCount);
            if (command == "continue")
                Interlocked.Increment(ref _continueCount);

            var response = await _client.SendAsync(command, arguments, ct);
            if (command == Volatile.Read(ref _heldCommand)
                && Interlocked.CompareExchange(ref _heldCommand, null, command) == command)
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
