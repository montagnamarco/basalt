using System.Text.Json.Nodes;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    /// <summary>A debugger thread exposed at the current stop.</summary>
    public sealed record StoppedThread(int Id, string Name);

    /// <summary>Selects a thread for frame inspection and stepping during a published stop.</summary>
    public async Task<StackFrame?> SelectStoppedThreadAsync(
        DebugStopContext context, int threadId, CancellationToken cancellationToken = default)
    {
        if (!ReferenceEquals(CurrentStopContext, context) || threadId == context.ThreadId)
            return null;

        var frames = await GetThreadCallStackAsync(threadId, cancellationToken).ConfigureAwait(false);
        if (frames.Count == 0) return null;

        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_stopStateGate)
            {
                if (!ReferenceEquals(CurrentStopContext, context)) return null;

                // Frame and variable references from the previous selection can still be in flight.
                AdvanceStopGeneration(paused: true);
                _currentThread = threadId;
                Volatile.Write(ref _shownGeneration, _stopGeneration);
                var selection = new DebugStopContext(_sessionId, _stopGeneration, threadId);
                Volatile.Write(ref _currentStopContext, selection);
                return frames[0] with { StopContext = selection };
            }
        }
        finally
        {
            _executionGate.Release();
        }
    }

    /// <summary>Reads the available threads for a published stop.</summary>
    public async Task<IReadOnlyList<StoppedThread>> GetStoppedThreadsAsync(
        DebugStopContext context, CancellationToken cancellationToken = default)
    {
        Task<JsonObject> pending;
        lock (_stopStateGate)
        {
            if (!ReferenceEquals(CurrentStopContext, context) || _client is not { } client || !IsPaused)
                return [];

            pending = client.SendAsync("threads", new JsonObject(), cancellationToken);
        }

        var response = await pending.ConfigureAwait(false);
        if (response["body"]?["threads"] is not JsonArray threads) return [];

        var availableThreads = new List<StoppedThread>(threads.Count);
        foreach (var thread in threads.OfType<JsonObject>())
        {
            if (thread["id"]?.GetValue<int>() is { } id)
                availableThreads.Add(new StoppedThread(id, thread["name"]?.GetValue<string>() ?? ""));
        }

        lock (_stopStateGate)
        {
            return ReferenceEquals(CurrentStopContext, context) ? availableThreads : [];
        }
    }
}
