using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>What happens when an agent ignores the request to stop.</summary>
public sealed class AgentSessionInterruptTests
{
    /// <remarks>
    /// The other way round, a prompt sent as soon as the turn ended could
    /// reach the program that was about to be dropped, and wait for ever.
    /// </remarks>
    [Fact]
    public async Task A_stuck_program_is_given_up_before_its_turn_is_said_to_be_over()
    {
        await using var session = new StubbornSession();
        using var cancellation = new CancellationTokenSource();

        var collected = session.CollectAsync("slow", cancellation.Token);
        await session.Prompted.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        var events = await collected.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled, IsProgramStuck: true), events[^1]);
        Assert.True(await session.TurnWasOpenWhenGivenUp.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <remarks>Starting reads the disk and starts a process, and the panel asks from the interface thread.</remarks>
    [Fact]
    public async Task Starting_never_runs_on_the_callers_thread()
    {
        await using var session = new StubbornSession();

        var starting = await Task.Factory.StartNew(
            () => (Thread: Environment.CurrentManagedThreadId, Start: session.StartAsync(default)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await starting.Start;

        Assert.NotEqual(starting.Thread, session.StartedOnThread);
    }

    private sealed class StubbornSession() : AgentSessionBase(TimeSpan.FromMilliseconds(20))
    {
        private readonly TaskCompletionSource _prompted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _givenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Prompted => _prompted.Task;

        public Task<bool> TurnWasOpenWhenGivenUp => _givenUp.Task;

        public override Task SelectModelAsync(string modelId, CancellationToken cancellation) => Task.CompletedTask;

        public int StartedOnThread { get; private set; }

        protected override Task<AgentSessionInfo> StartCoreAsync(CancellationToken cancellation)
        {
            StartedOnThread = Environment.CurrentManagedThreadId;
            return Task.FromResult(new AgentSessionInfo("session", [], null));
        }

        protected override Task RunTurnAsync(AgentPrompt prompt, AgentTurn turn)
        {
            _prompted.SetResult();
            return Task.CompletedTask;
        }

        protected override Task InterruptAsync(AgentTurn turn) => Task.CompletedTask;

        protected override Task OnInterruptTimedOutAsync()
        {
            _givenUp.SetResult(ActiveTurn is not null);
            return Task.CompletedTask;
        }

        protected override ValueTask DisposeCoreAsync() => ValueTask.CompletedTask;
    }
}
