using Basalt.Core.Services;
using Basalt.Shell.ViewModels;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

public sealed class RunToHereLifecycleContractTests
{
    private const string Source = "/synthetic/Program.vb";

    [Fact]
    public async Task DeclinedStartAndExplicitStopRemoveOnlyOwnedBreakpoint()
    {
        using var session = new DebugSession();
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        Assert.Empty(session.BreakpointsIn(Source));

        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 8, _ => Task.CompletedTask);
        Assert.Contains(session.BreakpointsIn(Source), breakpoint => breakpoint.Line == 8);
        await session.StopAsync();
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserEditedOrReplacedBreakpointSurvivesPause(bool replaced)
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        if (replaced)
        {
            await session.ToggleBreakpointAsync(Source, 7);
            await session.ToggleBreakpointAsync(Source, 7);
        }
        else await session.SetBreakpointConditionAsync(Source, 7, "value > 0");
        var userBreakpoint = Assert.Single(session.BreakpointsIn(Source));
        service.Pause(7);
        Assert.Same(userBreakpoint, Assert.Single(session.BreakpointsIn(Source)));
    }

    [Fact]
    public async Task ExistingDisabledConditionalBreakpointRemainsUntouched()
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.ToggleBreakpointAsync(Source, 7);
        await session.SetBreakpointEnabledAsync(Source, 7, false);
        await session.SetBreakpointConditionAsync(Source, 7, "value > 0");
        await session.SetBreakpointHitCountAsync(Source, 7, 3);
        var existing = Assert.Single(session.BreakpointsIn(Source));
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        service.Pause(9);
        Assert.Same(existing, Assert.Single(session.BreakpointsIn(Source)));
        Assert.False(existing.Enabled);
        Assert.Equal("value > 0", existing.Condition);
        Assert.Equal(3, existing.HitCount);
    }

    [Fact]
    public async Task OldServiceEventsCannotRetireANewerOperation()
    {
        using var session = new DebugSession();
        var oldService = new RunningService();
        await session.StartWithAsync(oldService, "old.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        await session.StopAsync();
        var newService = new RunningService();
        await session.StartWithAsync(newService, "new.dll", null);
        await session.RunToHereAsync(Source, 8, _ => Task.CompletedTask);
        oldService.Pause(7);
        oldService.Exit();
        Assert.Equal(8, Assert.Single(session.BreakpointsIn(Source)).Line);
        newService.Pause(8);
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Fact]
    public async Task RetargetedOwnedBreakpointIsRemovedAtItsNewPath()
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        const string moved = "/synthetic/Moved.vb";
        session.RetargetBreakpoints(Source, moved);
        service.Pause(7);
        Assert.Empty(session.BreakpointsIn(moved));
    }

    [Fact]
    public async Task StopDuringSupersessionCannotLeaveANewTemporaryBreakpoint()
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        session.BreakpointsChanged += (_, path) =>
        {
            if (path == Source && session.BreakpointsIn(Source).Count == 0) _ = session.StopAsync();
        };
        await session.RunToHereAsync(Source, 8, _ => Task.CompletedTask);
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitOrTerminalFailureRetiresTheTemporaryBreakpoint(bool fault)
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        if (fault) service.Fail();
        else service.Exit();
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Fact]
    public async Task DisposeRetiresTemporaryBreakpoint()
    {
        var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        await session.RunToHereAsync(Source, 7, _ => Task.CompletedTask);
        session.Dispose();
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Fact]
    public async Task StopWhileInstallationIsHeldPreventsContinuation()
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "synthetic.dll", null);
        service.HoldBreakpoints = true;
        var continued = false;
        var operation = session.RunToHereAsync(Source, 7, _ =>
        {
            continued = true;
            return Task.CompletedTask;
        });
        try
        {
            await service.BreakpointsHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await session.StopAsync();
            Assert.Empty(session.BreakpointsIn(Source));
        }
        finally
        {
            service.ReleaseBreakpoints();
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(continued);
    }

    [Fact]
    public async Task StaleStartupCannotStopAReplacementSession()
    {
        using var session = new DebugSession();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = session.RunToHereAsync(Source, 7, async lease =>
        {
            entered.TrySetResult();
            await release.Task;
            await session.StartAsync("synthetic.dll", LaunchOptions.In(null), lease);
        });
        var replacement = new RunningService();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await session.StopAsync();
            await session.StartWithAsync(replacement, "new.dll", null);
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(replacement.IsRunning);
            Assert.True(session.IsRunning);
            Assert.Empty(session.BreakpointsIn(Source));
        }
        finally
        {
            release.TrySetResult();
            await session.StopAsync();
        }
    }

    [Fact]
    public async Task LateExitOfAlreadyEndedServiceDoesNotCancelPendingLaunch()
    {
        using var session = new DebugSession();
        var service = new RunningService();
        await session.StartWithAsync(service, "old.dll", null);
        service.EndSilently();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = session.RunToHereAsync(Source, 7, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            service.Exit();
            Assert.Equal(7, Assert.Single(session.BreakpointsIn(Source)).Line);
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Empty(session.BreakpointsIn(Source));
    }

    [Fact]
    public async Task OlderPublicStartCannotSupersedePendingRunToHereDuringStop()
    {
        using var session = new DebugSession();
        var oldService = new RunningService();
        await session.StartWithAsync(oldService, "old.dll", null);
        oldService.HoldStop = true;
        var oldStart = session.StartAsync("unused.dll", LaunchOptions.In(null));
        await oldService.StopHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = session.RunToHereAsync(Source, 8, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            oldService.ReleaseStop();
            await oldStart.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(8, Assert.Single(session.BreakpointsIn(Source)).Line);
        }
        finally
        {
            oldService.ReleaseStop();
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class RunningService : IDebugSessionService
    {
        public bool IsRunning { get; private set; } = true;
        public bool IsPaused { get; private set; }
        public event EventHandler<StackFrame>? Paused;
        public event EventHandler? Resumed { add { } remove { } }
        public event EventHandler<int>? Exited;
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler? Started { add { } remove { } }
        public event EventHandler<Exception>? Faulted;
        public bool HoldBreakpoints { get; set; }
        public bool HoldStop { get; set; }
        public TaskCompletionSource StopHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseStop() => _stopRelease.TrySetResult();
        public void EndSilently() => IsRunning = false;
        public TaskCompletionSource BreakpointsHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _breakpointsRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseBreakpoints() => _breakpointsRelease.TrySetResult();
        public void Pause(int line)
        {
            IsPaused = true;
            Paused?.Invoke(this, new StackFrame("Main", Source, line));
        }
        public void Exit()
        {
            IsRunning = false;
            Exited?.Invoke(this, 0);
        }
        public void Fail()
        {
            IsRunning = false;
            Faulted?.Invoke(this, new IOException("Synthetic failure"));
        }
        public Task LaunchAsync(string assemblyPath, string? workingDirectory = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task AttachAsync(int processId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetBreakpointsAsync(string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken ct = default)
        {
            if (!HoldBreakpoints) return Task.CompletedTask;
            BreakpointsHeld.TrySetResult();
            return _breakpointsRelease.Task;
        }
        public Task ContinueAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOverAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepIntoAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StackFrame>>([]);
        public Task<IReadOnlyList<VariableValue>> GetLocalsAsync(int frameIndex, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VariableValue>>([]);
        public Task<string?> EvaluateAsync(string expression, int frameIndex, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<VariableValue>> ExpandAsync(int reference, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VariableValue>>([]);
        public Task<ReplEvaluation> EvaluateReplAsync(string text, bool isExpression, int frameIndex, CancellationToken ct = default) => Task.FromResult(new ReplEvaluation(false, ""));
        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            if (!HoldStop) return Task.CompletedTask;
            StopHeld.TrySetResult();
            return _stopRelease.Task;
        }
        public void Dispose() { }
    }
}
