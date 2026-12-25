using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>
/// One turn in progress: the events the panel reads, and the permissions the
/// agent is waiting on.
/// </summary>
internal sealed class AgentTurn
{
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly List<AgentPermissionRequest> _open = [];
    private readonly object _gate = new();
    private readonly Action _onEnded;

    public AgentTurn(Action onEnded) => _onEnded = onEnded;

    public bool IsEnded { get; private set; }

    /// <summary>The user asked to stop: permissions the agent still waits on are answered "cancelled", not "no".</summary>
    public bool IsCancelling { get; private set; }

    public void Emit(AgentEvent agentEvent)
    {
        lock (_gate)
        {
            if (IsEnded) return;
            _events.Writer.TryWrite(agentEvent);
        }
    }

    /// <summary>Shows the request to the panel; a turn that is over answers it "reject" at once.</summary>
    public AgentPermissionRequest Ask(AgentPermissionRequest request)
    {
        lock (_gate)
        {
            if (IsEnded)
            {
                request.TryAnswer(AgentPermission.Reject);
                return request;
            }

            _open.Add(request);
            _events.Writer.TryWrite(request);
        }

        return request;
    }

    public void MarkCancelling()
    {
        List<AgentPermissionRequest> open;

        lock (_gate)
        {
            IsCancelling = true;
            open = [.. _open];
        }

        foreach (var request in open) request.TryAnswer(AgentPermission.Reject);
    }

    /// <summary>Ends the turn; only the first call counts.</summary>
    public void End(AgentTurnEnd reason, string? message = null, bool isProgramStuck = false)
    {
        List<AgentPermissionRequest> open;

        lock (_gate)
        {
            if (IsEnded) return;

            IsEnded = true;
            open = [.. _open];
            _events.Writer.TryWrite(new AgentTurnEnded(reason, message, isProgramStuck));
            _events.Writer.TryComplete();
        }

        foreach (var request in open) request.TryAnswer(AgentPermission.Reject);

        _onEnded();
    }

    public IAsyncEnumerable<AgentEvent> ReadAsync() => _events.Reader.ReadAllAsync();
}

/// <summary>
/// What every protocol shares: starting once, one turn at a time, cancelling
/// by interrupting, and a turn that always ends with <see cref="AgentTurnEnded"/>.
/// </summary>
internal abstract class AgentSessionBase : IAgentSession
{
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _turnGate = new();
    private readonly TimeSpan _interruptTimeout;
    private AgentSessionInfo? _info;
    private AgentTurn? _activeTurn;
    private bool _disposed;

    protected AgentSessionBase(TimeSpan? interruptTimeout) =>
        _interruptTimeout = interruptTimeout ?? TimeSpan.FromSeconds(10);

    protected AgentTurn? ActiveTurn
    {
        get
        {
            lock (_turnGate) return _activeTurn is { IsEnded: false } turn ? turn : null;
        }
    }

    /// <remarks>
    /// On a worker thread whoever asks: with nothing to wait for, everything up to and including the
    /// start of the program would otherwise run on the caller's, which is the interface's.
    /// </remarks>
    public Task<AgentSessionInfo> StartAsync(CancellationToken cancellation) =>
        Task.Run(() => StartOnWorkerAsync(cancellation), cancellation);

    private async Task<AgentSessionInfo> StartOnWorkerAsync(CancellationToken cancellation)
    {
        await _startGate.WaitAsync(cancellation).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _info ??= await StartCoreAsync(cancellation).ConfigureAwait(false);

            return _info;
        }
        finally
        {
            _startGate.Release();
        }
    }

    protected abstract Task<AgentSessionInfo> StartCoreAsync(CancellationToken cancellation);

    /// <summary>Sends the prompt. It may return when the agent has it (the turn then ends by a message) or when the turn is over.</summary>
    protected abstract Task RunTurnAsync(AgentPrompt prompt, AgentTurn turn);

    /// <summary>Asks the agent to stop the turn; it answers by ending it.</summary>
    protected abstract Task InterruptAsync(AgentTurn turn);

    /// <summary>
    /// The agent did not stop in time. Called before the turn ends, so whatever
    /// the next prompt must not find has to be gone before the first await.
    /// </summary>
    protected virtual Task OnInterruptTimedOutAsync() => Task.CompletedTask;

    public abstract Task SelectModelAsync(string modelId, CancellationToken cancellation);

    public async IAsyncEnumerable<AgentEvent> PromptAsync(
        AgentPrompt prompt, [EnumeratorCancellation] CancellationToken cancellation)
    {
        var failure = await TryStartAsync(cancellation).ConfigureAwait(false);

        if (failure is not null)
        {
            yield return failure;
            yield break;
        }

        var turn = BeginTurn();

        using var cancelled = cancellation.UnsafeRegister(_ => _ = CancelAsync(turn), null);

        if (cancellation.IsCancellationRequested)
        {
            turn.End(AgentTurnEnd.Cancelled);
        }
        else
        {
            _ = Task.Run(() => DriveAsync(prompt, turn), CancellationToken.None);
        }

        try
        {
            await foreach (var agentEvent in turn.ReadAsync().ConfigureAwait(false)) yield return agentEvent;
        }
        finally
        {
            // A panel that stops reading has left the turn: stop the agent too.
            if (!turn.IsEnded) _ = CancelAsync(turn);
        }
    }

    /// <summary>The failure to report as the turn's end, or null once started; sign-in propagates as it is.</summary>
    private async Task<AgentTurnEnded?> TryStartAsync(CancellationToken cancellation)
    {
        try
        {
            await StartAsync(cancellation).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return new AgentTurnEnded(AgentTurnEnd.Cancelled);
        }
        catch (Exception ex) when (ex is not (AgentSignInRequiredException or ObjectDisposedException))
        {
            return new AgentTurnEnded(AgentTurnEnd.Failed, ex.Message);
        }
    }

    private AgentTurn BeginTurn()
    {
        lock (_turnGate)
        {
            if (_activeTurn is { IsEnded: false }) throw new InvalidOperationException(Localizer.Get(StringKeys.AgentSessionTurnBusy));

            AgentTurn? created = null;
            created = new AgentTurn(() => ReleaseTurn(created!));
            _activeTurn = created;

            return created;
        }
    }

    private void ReleaseTurn(AgentTurn turn)
    {
        lock (_turnGate)
        {
            if (ReferenceEquals(_activeTurn, turn)) _activeTurn = null;
        }
    }

    private async Task DriveAsync(AgentPrompt prompt, AgentTurn turn)
    {
        try
        {
            await RunTurnAsync(prompt, turn).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            turn.End(turn.IsCancelling ? AgentTurnEnd.Cancelled : AgentTurnEnd.Failed, ex.Message);
        }
    }

    private async Task CancelAsync(AgentTurn turn)
    {
        if (turn.IsEnded) return;

        turn.MarkCancelling();

        // Not awaited: an agent that never answers the interrupt must not stop the wait below from ending the turn.
        _ = InterruptQuietlyAsync(turn);

        await Task.Delay(_interruptTimeout).ConfigureAwait(false);

        if (turn.IsEnded) return;

        // The agent is given up before the turn is said to be over: the next
        // prompt may follow at once, and it must not go to a program that is
        // being dropped, where nobody would ever answer it.
        var dropping = OnInterruptTimedOutAsync();
        turn.End(AgentTurnEnd.Cancelled, isProgramStuck: true);
        await dropping.ConfigureAwait(false);
    }

    private async Task InterruptQuietlyAsync(AgentTurn turn)
    {
        try
        {
            await InterruptAsync(turn).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The agent is not listening; the wait in CancelAsync ends the turn anyway.
        }
    }

    /// <summary>The agent program is gone: the turn in progress cannot finish.</summary>
    protected void FailActiveTurn(string message) => ActiveTurn?.End(AgentTurnEnd.Failed, message);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        ActiveTurn?.End(AgentTurnEnd.Cancelled);
        await DisposeCoreAsync().ConfigureAwait(false);
    }

    protected abstract ValueTask DisposeCoreAsync();
}

internal static class AgentPromptText
{
    /// <summary>What the agent reads: the IDE's context, then what the user wrote.</summary>
    public static string Combined(this AgentPrompt prompt) =>
        prompt.Context.Length == 0 ? prompt.Text : $"{prompt.Context}\n\n{prompt.Text}";
}
