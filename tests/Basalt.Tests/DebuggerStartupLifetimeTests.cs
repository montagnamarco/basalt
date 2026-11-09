using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Checks startup lifetimes against real adapter events and replies.</summary>
public sealed class DebuggerStartupLifetimeTests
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
    public async Task BreakpointUpdateWaitsForInitializedEvent()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NewRoot();

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var connection = new DelayedConnection(adapter!) { HoldInitialized = true };
            using var service = new NetCoreDebugService(() => connection);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = NewCompletion<StackFrame>();
            var exited = NewCompletion<int>();
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            service.Exited += (_, code) => exited.TrySetResult(code);
            var launch = service.LaunchAsync(assembly, root, timeout.Token);
            Task? set = null;

            try
            {
                await connection.InitializedHeld.Task.WaitAsync(timeout.Token);
                set = service.SetBreakpointsAsync(
                    source, [new Breakpoint(source, 6, Condition: "i = 5")], timeout.Token);
                await Task.Delay(250, timeout.Token);
                Assert.Equal(0, connection.BreakpointCount);

                connection.ReleaseInitialized();
                await Task.WhenAll(launch, set).WaitAsync(timeout.Token);
                var nextEvent = await Task.WhenAny(paused.Task, exited.Task).WaitAsync(timeout.Token);
                Assert.True(nextEvent == paused.Task, "The program exited before the breakpoint was installed.");
                Assert.Equal(6, (await paused.Task).Line);
                var locals = await service.GetLocalsAsync(0, timeout.Token);
                Assert.Equal("5", locals.Single(variable => variable.Name == "i").Value);
                Assert.Equal("10", locals.Single(variable => variable.Name == "total").Value);
            }
            finally
            {
                connection.ReleaseInitialized();
                await launch.WaitAsync(TimeSpan.FromSeconds(30));
                if (set is not null)
                    await set.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task AdapterExitDuringPreparationEndsLaunchWithoutConfigurationDone()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NewRoot();

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var connection = new DelayedConnection(adapter!);
            using var service = new NetCoreDebugService(() => connection);
            using var cancellation = new CancellationTokenSource();
            var prepared = NewCompletion();
            var release = NewCompletion();
            service.BreakpointsPreparedForTests = async () =>
            {
                prepared.TrySetResult();
                await release.Task;
            };
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)]);
            var launch = service.LaunchAsync(assembly, root, cancellation.Token);

            try
            {
                await prepared.Task.WaitAsync(TimeSpan.FromSeconds(30));
                connection.Dispose();
                release.TrySetResult();
                var completed = await Task.WhenAny(launch, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(launch, completed);
                Assert.Equal(0, connection.ConfigurationDoneCount);
                Assert.False(service.IsRunning);
            }
            finally
            {
                release.TrySetResult();
                await cancellation.CancelAsync();
                try
                {
                    await launch.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception exception) when (exception is OperationCanceledException or IOException
                    or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task OldAttachRefusalCannotStopAReplacementSession()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NewRoot();

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var first = new DelayedConnection(adapter!) { HoldConfigurationResponse = true };
            using var second = new DelayedConnection(adapter!);
            var connectionCount = 0;
            using var service = new NetCoreDebugService(() =>
                Interlocked.Increment(ref connectionCount) == 1 ? first : second);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = NewCompletion<StackFrame>();
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            var attach = service.AttachAsync(int.MaxValue, timeout.Token);

            try
            {
                var refusal = await first.ConfigurationResponseHeld.Task.WaitAsync(timeout.Token);
                Assert.False(refusal["success"]?.GetValue<bool>(), "The real adapter did not refuse the missing process.");
                await service.StopAsync(timeout.Token);
                await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)], timeout.Token);
                await service.LaunchAsync(assembly, root, timeout.Token);
                Assert.Equal(6, (await paused.Task.WaitAsync(timeout.Token)).Line);
                first.ReleaseConfiguration();

                try
                {
                    await attach.WaitAsync(timeout.Token);
                }
                catch (InvalidOperationException)
                {
                }

                Assert.True(service.IsRunning, "An old attach refusal stopped the replacement session.");
                var locals = await service.GetLocalsAsync(0, timeout.Token);
                Assert.Equal("1", locals.Single(variable => variable.Name == "i").Value);
            }
            finally
            {
                first.ReleaseConfiguration();
                try
                {
                    await attach.WaitAsync(TimeSpan.FromSeconds(30));
                }
                catch (Exception exception) when (exception is InvalidOperationException or IOException
                    or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private static string NewRoot() => NetCoreDebugService.ResolvePath(Path.Combine(
        Path.GetTempPath(), "basalt-debug-startup", Guid.NewGuid().ToString("N")));

    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class DelayedConnection : IDapConnection
    {
        private readonly DapClient _client;
        private readonly TaskCompletionSource _releaseInitialized = NewCompletion();
        private readonly TaskCompletionSource _releaseConfiguration = NewCompletion();
        private int _disposed;
        private int _breakpointCount;
        private int _configurationDoneCount;

        public DelayedConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += ForwardEvent;
            _client.Exited += (_, code) => Exited?.Invoke(this, code);
        }

        public bool HoldInitialized { get; init; }
        public bool HoldConfigurationResponse { get; init; }
        public bool IsRunning => Volatile.Read(ref _disposed) == 0 && _client.IsRunning;
        public int BreakpointCount => Volatile.Read(ref _breakpointCount);
        public int ConfigurationDoneCount => Volatile.Read(ref _configurationDoneCount);
        public TaskCompletionSource InitializedHeld { get; } = NewCompletion();
        public TaskCompletionSource<JsonObject> ConfigurationResponseHeld { get; } = NewCompletion<JsonObject>();
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;

        public void ReleaseInitialized() => _releaseInitialized.TrySetResult();
        public void ReleaseConfiguration() => _releaseConfiguration.TrySetResult();

        private void ForwardEvent(object? sender, DapEvent dapEvent)
        {
            if (HoldInitialized && dapEvent.Name == "initialized")
            {
                InitializedHeld.TrySetResult();
                _ = ForwardInitializedAsync(dapEvent);
                return;
            }

            EventReceived?.Invoke(this, dapEvent);
        }

        private async Task ForwardInitializedAsync(DapEvent dapEvent)
        {
            await _releaseInitialized.Task;
            EventReceived?.Invoke(this, dapEvent);
        }

        public async Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            Count(command);
            var response = await _client.SendAsync(command, arguments, ct);
            if (HoldConfigurationResponse && command == "configurationDone")
            {
                ConfigurationResponseHeld.TrySetResult(response);
                await _releaseConfiguration.Task.WaitAsync(ct);
            }

            return response;
        }

        public void Send(string command, JsonObject? arguments = null)
        {
            Count(command);
            _client.Send(command, arguments);
        }

        private void Count(string command)
        {
            if (command == "setBreakpoints")
                Interlocked.Increment(ref _breakpointCount);
            if (command == "configurationDone")
                Interlocked.Increment(ref _configurationDoneCount);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _client.Dispose();
        }
    }
}
