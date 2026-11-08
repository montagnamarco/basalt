using System.Text.Json.Nodes;
using Basalt.Core.Localization;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    private readonly Lock _stopStateGate = new();
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private CancellationTokenSource _sessionLifetime = new();
    private Guid _sessionId;
    private DebugStopContext? _currentStopContext;

    /// <inheritdoc />
    public DebugStopContext? CurrentStopContext => Volatile.Read(ref _currentStopContext);

    private sealed record ExecutionStop(IDapConnection Client, int Generation, int ThreadId);

    private ExecutionStop? CaptureExecutionStop()
    {
        lock (_stopStateGate)
        {
            return _client is { } client && IsPaused
                ? new ExecutionStop(client, _stopGeneration, _currentThread)
                : null;
        }
    }

    private bool IsCurrentExecutionStop(ExecutionStop stop) =>
        ReferenceEquals(_client, stop.Client) && IsPaused && _stopGeneration == stop.Generation;

    private void TrySelectThread(IDapConnection client, int generation, int threadId)
    {
        lock (_stopStateGate)
        {
            if (ReferenceEquals(_client, client) && _stopGeneration == generation)
                _currentThread = threadId;
        }
    }

    private void AdvanceStopGeneration(bool paused)
    {
        lock (_stopStateGate)
        {
            Interlocked.Increment(ref _stopGeneration);
            IsPaused = paused;
            Volatile.Write(ref _currentStopContext, null);
        }
    }

    private async Task ResumeAtStopAsync(
        string command, ExecutionStop stop, bool reportResume, CancellationToken cancellationToken)
    {
        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int resumeGeneration;
            lock (_stopStateGate)
            {
                if (!IsCurrentExecutionStop(stop)) return;

                AdvanceStopGeneration(paused: false);
                resumeGeneration = _stopGeneration;
            }

            if (reportResume) Resumed?.Invoke(this, EventArgs.Empty);

            Task<JsonObject> response;
            lock (_stopStateGate)
            {
                if (!ReferenceEquals(_client, stop.Client) || IsPaused || _stopGeneration != resumeGeneration) return;

                response = stop.Client.SendAsync(command, new JsonObject { ["threadId"] = stop.ThreadId }, cancellationToken);
            }

            await response.ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ReplEvaluation> EvaluateReplAtStopAsync(
        string text, bool isExpression, int frameIndex, DebugStopContext context, CancellationToken ct = default)
    {
        if (!ReferenceEquals(CurrentStopContext, context))
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateStale));

        if (!isExpression)
            return await AssignLocalAtStopAsync(text, frameIndex, context, ct).ConfigureAwait(false);

        var stop = CaptureExecutionStop();
        if (stop is null) return StaleAssignment();
        await _executionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
            return await EvaluateReplCoreAsync(text, frameIndex, stop, context, ct).ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<ReplEvaluation> EvaluateReplAsync(
        string text, bool isExpression, int frameIndex, CancellationToken ct = default)
    {
        if (!isExpression) return AssignLocalAtStopAsync(text, frameIndex, CurrentStopContext, ct);

        return CurrentStopContext is { } context
            ? EvaluateReplAtStopAsync(text, isExpression, frameIndex, context, ct)
            : Task.FromResult(new ReplEvaluation(false, ""));
    }

    private async Task<(JsonObject? Response, ReplEvaluation? Failure)> DispatchCapturedReplAsync(
        ExecutionStop stop, DebugStopContext context, JsonObject arguments, CancellationToken callerCancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetime.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        Task<JsonObject> pending;
        lock (_stopStateGate)
        {
            callerCancellation.ThrowIfCancellationRequested();
            if (!IsCurrentAssignment(stop, context)) return (null, StaleAssignment());

            pending = stop.Client.SendAsync("evaluate", arguments, lifetime.Token);
        }

        try
        {
            return (await pending.ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            var message = Localizer.Get(StringKeys.ImmediateEvaluationUncertain);
            var stopped = await StopTimedOutExecutionAsync(stop, context, message).ConfigureAwait(false);
            return (null, new ReplEvaluation(false,
                stopped ? message : Localizer.Get(StringKeys.ImmediateSessionEnded)));
        }
    }

    private async Task<bool> StopTimedOutExecutionAsync(
        ExecutionStop stop, DebugStopContext context, string message)
    {
        IDapConnection? client;
        Task<JsonObject>? answer;
        lock (_stopStateGate)
        {
            if (!IsCurrentAssignment(stop, context)) return false;

            answer = BeginStop(out client);
            // Publish before a replacement session can start, never against it.
            Faulted?.Invoke(this, new TimeoutException(message));
        }

        if (client is not null)
            await CompleteStopAsync(client, answer, CancellationToken.None).ConfigureAwait(false);

        return true;
    }
}
