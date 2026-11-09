using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Checks ordering of prepared breakpoint updates through a real adapter.</summary>
public sealed class BreakpointPreparationLifetimeTests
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

    [Fact]
    public async Task OlderPreparedConditionCannotReplaceANewerCondition()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-breakpoint-preparation", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var connection = new CountingConnection(adapter!);
            using var service = new NetCoreDebugService(() => connection);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var firstPause = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondPause = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pauseCount = 0;
            service.Paused += (_, frame) =>
            {
                if (Interlocked.Increment(ref pauseCount) == 1)
                    firstPause.TrySetResult(frame);
                else
                    secondPause.TrySetResult(frame);
            };
            service.Exited += (_, code) => exited.TrySetResult(code);

            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            var firstFrame = await firstPause.Task.WaitAsync(timeout.Token);
            Assert.Equal(6, firstFrame.Line);
            var firstLocals = await service.GetLocalsAsync(0, timeout.Token);
            Assert.Equal("1", firstLocals.Single(variable => variable.Name == "i").Value);
            Assert.Equal(1, connection.BreakpointRequestCount);

            var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparationCount = 0;
            service.BreakpointsPreparedForTests = async () =>
            {
                if (Interlocked.Increment(ref preparationCount) != 1) return;
                prepared.TrySetResult();
                await release.Task;
            };

            var oldSet = service.SetBreakpointsAsync(
                source, [new Breakpoint(source, 6, Condition: "i = 4")], timeout.Token);
            try
            {
                await prepared.Task.WaitAsync(timeout.Token);
                await service.SetBreakpointsAsync(
                    source, [new Breakpoint(source, 6, Condition: "i = 5")], timeout.Token);
                Assert.Equal(2, connection.BreakpointRequestCount);

                release.TrySetResult();
                await oldSet.WaitAsync(timeout.Token);
                Assert.Equal(2, connection.BreakpointRequestCount);
            }
            finally
            {
                release.TrySetResult();
                service.BreakpointsPreparedForTests = null;
                await oldSet.WaitAsync(TimeSpan.FromSeconds(30));
            }

            await service.ContinueAsync(timeout.Token);
            var nextEvent = await Task.WhenAny(secondPause.Task, exited.Task).WaitAsync(timeout.Token);
            Assert.True(nextEvent == secondPause.Task, "The program exited before reaching the newer breakpoint.");
            var secondFrame = await secondPause.Task;
            Assert.Equal(6, secondFrame.Line);
            var finalLocals = await service.GetLocalsAsync(0, timeout.Token);
            Assert.Equal("5", finalLocals.Single(variable => variable.Name == "i").Value);
            Assert.Equal("10", finalLocals.Single(variable => variable.Name == "total").Value);
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task StartupWaitsForTheLatestBreakpointPreparation()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-breakpoint-startup", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var connection = new CountingConnection(adapter!);
            using var service = new NetCoreDebugService(() => connection);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            service.Exited += (_, code) => exited.TrySetResult(code);

            await service.SetBreakpointsAsync(
                source, [new Breakpoint(source, 6, Condition: "i = 4")], timeout.Token);
            var oldPrepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var newPrepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparationCount = 0;
            service.BreakpointsPreparedForTests = async () =>
            {
                if (Interlocked.Increment(ref preparationCount) == 1)
                {
                    oldPrepared.TrySetResult();
                    await releaseOld.Task;
                    return;
                }

                newPrepared.TrySetResult();
                await releaseNew.Task;
            };

            var launch = service.LaunchAsync(assembly, root, timeout.Token);
            Task? newSet = null;
            try
            {
                await oldPrepared.Task.WaitAsync(timeout.Token);
                newSet = service.SetBreakpointsAsync(
                    source, [new Breakpoint(source, 6, Condition: "i = 5")], timeout.Token);
                await newPrepared.Task.WaitAsync(timeout.Token);
                releaseOld.TrySetResult();
                await Task.Delay(250, timeout.Token);

                Assert.Equal(0, connection.ConfigurationDoneCount);
                Assert.False(launch.IsCompleted, "Launch completed before the latest breakpoint was installed.");
                releaseNew.TrySetResult();
                await Task.WhenAll(launch, newSet).WaitAsync(timeout.Token);

                var nextEvent = await Task.WhenAny(paused.Task, exited.Task).WaitAsync(timeout.Token);
                Assert.True(nextEvent == paused.Task, "The program exited before reaching the latest breakpoint.");
                var frame = await paused.Task;
                Assert.Equal(6, frame.Line);
                var locals = await service.GetLocalsAsync(0, timeout.Token);
                Assert.Equal("5", locals.Single(variable => variable.Name == "i").Value);
                Assert.Equal("10", locals.Single(variable => variable.Name == "total").Value);
            }
            finally
            {
                releaseOld.TrySetResult();
                releaseNew.TrySetResult();
                service.BreakpointsPreparedForTests = null;
                await launch.WaitAsync(TimeSpan.FromSeconds(30));
                if (newSet is not null)
                    await newSet.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private sealed class CountingConnection : IDapConnection
    {
        private readonly DapClient _client;
        private int _breakpointRequestCount;
        private int _configurationDoneCount;

        public CountingConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += (_, dapEvent) => EventReceived?.Invoke(this, dapEvent);
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool IsRunning => _client.IsRunning;
        public int BreakpointRequestCount => Volatile.Read(ref _breakpointRequestCount);
        public int ConfigurationDoneCount => Volatile.Read(ref _configurationDoneCount);
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            CountRequest(command);
            return _client.SendAsync(command, arguments, ct);
        }

        public void Send(string command, JsonObject? arguments = null)
        {
            CountRequest(command);
            _client.Send(command, arguments);
        }

        private void CountRequest(string command)
        {
            if (command == "setBreakpoints")
                Interlocked.Increment(ref _breakpointRequestCount);
            if (command == "configurationDone")
                Interlocked.Increment(ref _configurationDoneCount);
        }

        public void Dispose() => _client.Dispose();
    }
}
