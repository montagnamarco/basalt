using System.Text.Json.Nodes;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    private readonly Dictionary<string, IReadOnlyList<Breakpoint>> _completedBreakpointRequests = new(StringComparer.Ordinal);
    private bool _breakpointsReady;
    internal Func<Task>? BreakpointsPreparedForTests { get; set; }

    /// <inheritdoc />
    public async Task SetBreakpointsAsync(
        string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken ct = default)
    {
        var snapshot = breakpoints.ToArray();
        IDapConnection? client;
        lock (_stopStateGate)
        {
            _breakpoints[filePath] = snapshot;
            client = _breakpointsReady ? _client : null;
        }

        if (client is null) return;
        await SendBreakpointsAsync(client, filePath, snapshot, ct).ConfigureAwait(false);
    }

    private async Task ResendBreakpointsAsync(IDapConnection client, CancellationToken cancellationToken)
    {
        KeyValuePair<string, IReadOnlyList<Breakpoint>>[] requests;
        lock (_stopStateGate)
        {
            requests = _breakpoints
                .Where(request => !IsCompletedBreakpointRequest(request.Key, request.Value))
                .ToArray();
        }

        foreach (var (filePath, breakpoints) in requests)
            await SendBreakpointsAsync(client, filePath, breakpoints, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendBreakpointsAsync(
        IDapConnection client, string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken cancellationToken)
    {
        lock (_stopStateGate)
        {
            if (!IsCurrentBreakpointRequest(client, filePath, breakpoints)) return;
        }

        var prepared = await Task.Run(
            () => PrepareBreakpoints(filePath, breakpoints, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (BreakpointsPreparedForTests is { } hold) await hold().ConfigureAwait(false);

        Task<JsonObject> response;
        lock (_stopStateGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentBreakpointRequest(client, filePath, breakpoints) || !client.IsRunning) return;

            if (prepared.ResolvedPath != filePath) _pathsAsGiven[prepared.ResolvedPath] = filePath;
            response = client.SendAsync("setBreakpoints", prepared.Arguments, cancellationToken);
        }

        await response.ConfigureAwait(false);
        lock (_stopStateGate)
        {
            // Completion orders startup; it does not assert that every
            // breakpoint is verified before its module has been loaded.
            if (IsCurrentBreakpointRequest(client, filePath, breakpoints))
                _completedBreakpointRequests[filePath] = breakpoints;
        }
    }

    private async Task ConfigureBreakpointsAndDispatchAsync(
        IDapConnection client, Action dispatch, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ResendBreakpointsAsync(client, cancellationToken).ConfigureAwait(false);
            lock (_stopStateGate)
            {
                if (SessionEnded(client) || !_breakpointsReady)
                    throw new ObjectDisposedException(nameof(NetCoreDebugService));

                if (_breakpoints.Any(request => !IsCompletedBreakpointRequest(request.Key, request.Value)))
                    continue;

                // Latest-version validation and configurationDone share the
                // same gate as new breakpoint choices and session replacement.
                dispatch();
                return;
            }
        }
    }

    private bool IsCompletedBreakpointRequest(string filePath, IReadOnlyList<Breakpoint> breakpoints) =>
        _completedBreakpointRequests.TryGetValue(filePath, out var completed)
        && ReferenceEquals(completed, breakpoints);

    private bool IsCurrentBreakpointRequest(
        IDapConnection client, string filePath, IReadOnlyList<Breakpoint> breakpoints) =>
        _breakpointsReady
        && ReferenceEquals(_client, client)
        && _breakpoints.TryGetValue(filePath, out var current)
        && ReferenceEquals(current, breakpoints);

    private static (string ResolvedPath, JsonObject Arguments) PrepareBreakpoints(
        string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken cancellationToken)
    {
        var lines = new JsonArray();
        foreach (var breakpoint in breakpoints.Where(breakpoint => breakpoint.Enabled))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = new JsonObject { ["line"] = breakpoint.Line };
            if (breakpoint.Condition is { Length: > 0 } condition)
                entry["condition"] = IsBasicSource(filePath)
                    ? VbConditionTranslator.ToEvaluatorSyntax(condition)
                    : condition;

            // The adapter ignores hitCondition. OnStopped counts passes and
            // silently resumes early stops instead (measured on netcoredbg 3.2.0).
            lines.Add(entry);
        }

        var resolved = ResolvePath(filePath);
        return (resolved, new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = resolved },
            ["breakpoints"] = lines
        });
    }
}
