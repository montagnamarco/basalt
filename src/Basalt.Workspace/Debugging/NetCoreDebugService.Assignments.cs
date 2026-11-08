using System.Text.Json.Nodes;
using Basalt.Core.Localization;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    /// <summary>Bounds an acknowledged write and its independent readback, not the user's thinking time.</summary>
    internal TimeSpan AssignmentTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private sealed record WritableLocal(int ScopeReference, string AdapterName);

    private async Task<ReplEvaluation> AssignLocalAtStopAsync(
        string text, int frameIndex, DebugStopContext? context, CancellationToken cancellationToken)
    {
        var assignment = await Task.Run(() => DebugLocalAssignment.Parse(text), cancellationToken).ConfigureAwait(false);
        if (assignment is null) return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateNoStatements));
        if (context is null) return StaleAssignment();

        var stop = CaptureExecutionStop();
        if (stop is null || !ReferenceEquals(CurrentStopContext, context)) return StaleAssignment();

        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AssignLocalCoreAsync(stop, context, frameIndex, assignment, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException
            || exception is InvalidOperationException && SessionEnded(stop.Client))
        {
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateSessionEnded));
        }
        finally
        {
            _executionGate.Release();
        }
    }

    private async Task<ReplEvaluation> AssignLocalCoreAsync(
        ExecutionStop stop, DebugStopContext context, int frameIndex, DebugLocalAssignment assignment,
        CancellationToken cancellationToken)
    {
        if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
        // The exception reader compensates for adapter frame-id bugs using a
        // heuristic. A write needs authoritative ids, so it never uses that guess.
        if (_stopReason == "exception")
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateAssignmentUnavailable, assignment.Name));
        var trace = await stop.Client.SendAsync("stackTrace", new JsonObject
        {
            ["threadId"] = context.ThreadId
        }, cancellationToken).ConfigureAwait(false);
        if (trace["body"]?["stackFrames"] is not JsonArray frames
            || frameIndex < 0 || frameIndex >= frames.Count
            || frames[frameIndex] is not JsonObject frame || frame["id"]?.GetValue<int>() is not int frameId)
            return StaleAssignment();
        if (!IsBasicSource(SourcePathOf(frame)))
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateNoStatements));

        var local = await ResolveWritableLocalAsync(stop.Client, frameId, assignment.Name, cancellationToken)
            .ConfigureAwait(false);
        if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
        if (local is null)
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateAssignmentUnavailable, assignment.Name));

        return await WriteAndReadLocalAsync(stop, context, local, assignment.AdapterValue, cancellationToken)
            .ConfigureAwait(false);
    }

    private bool IsCurrentAssignment(ExecutionStop stop, DebugStopContext context)
    {
        lock (_stopStateGate)
        {
            return IsCurrentExecutionStop(stop) && IsStopShown
                && _currentThread == context.ThreadId && ReferenceEquals(_currentStopContext, context);
        }
    }

    private static ReplEvaluation StaleAssignment() =>
        new(false, Localizer.Get(StringKeys.ImmediateStale));

    private static ReplEvaluation InterruptedAssignment() =>
        new(false, Localizer.Get(StringKeys.ImmediateAssignmentInterrupted));

    private static async Task<WritableLocal?> ResolveWritableLocalAsync(
        IDapConnection client, int frameId, string name, CancellationToken cancellationToken)
    {
        var response = await client.SendAsync("scopes", new JsonObject { ["frameId"] = frameId }, cancellationToken)
            .ConfigureAwait(false);
        if (response["body"]?["scopes"] is not JsonArray scopes) return null;

        var matches = new List<(WritableLocal Local, bool ReadOnly)>();
        foreach (var scope in scopes.OfType<JsonObject>())
        {
            if (!IsLocalScope(scope)) continue;

            var reference = scope["variablesReference"]?.GetValue<int>() ?? 0;
            if (reference == 0) continue;

            var variables = await client.SendAsync("variables", new JsonObject { ["variablesReference"] = reference }, cancellationToken)
                .ConfigureAwait(false);
            if (variables["body"]?["variables"] is not JsonArray values) continue;
            foreach (var variable in values.OfType<JsonObject>())
            {
                var adapterName = variable["name"]?.GetValue<string>();
                if (!string.Equals(adapterName, name, StringComparison.OrdinalIgnoreCase)) continue;

                var attributes = variable["presentationHint"]?["attributes"] as JsonArray;
                var readOnly = attributes?.Any(attribute => attribute?.GetValue<string>() is "readOnly" or "constant") == true;
                matches.Add((new WritableLocal(reference, adapterName!), readOnly));
            }
        }

        return matches.Count == 1 && !matches[0].ReadOnly ? matches[0].Local : null;
    }

    private static bool IsLocalScope(JsonObject scope)
    {
        if (scope["presentationHint"]?.GetValue<string>() is "locals" or "arguments") return true;

        var name = scope["name"]?.GetValue<string>();
        return string.Equals(name, "Locals", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Arguments", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ReplEvaluation> WriteAndReadLocalAsync(
        ExecutionStop stop, DebugStopContext context, WritableLocal local, string value,
        CancellationToken callerCancellation)
    {
        using var mutation = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetime.Token);
        mutation.CancelAfter(AssignmentTimeout);
        Task<JsonObject> pending;
        lock (_stopStateGate)
        {
            callerCancellation.ThrowIfCancellationRequested();
            if (!IsCurrentAssignment(stop, context)) return StaleAssignment();

            pending = stop.Client.SendAsync("setVariable", new JsonObject
            {
                ["variablesReference"] = local.ScopeReference,
                ["name"] = local.AdapterName,
                ["value"] = value
            }, mutation.Token);
        }

        try
        {
            // Once sent, cancellation cannot retract a write. Keep the execution
            // gate through acknowledgement and readback, or terminate the session.
            var response = await pending.ConfigureAwait(false);
            if (!IsCurrentAssignment(stop, context)) return InterruptedAssignment();
            if (response["success"]?.GetValue<bool>() != true)
                return new ReplEvaluation(false, response["message"]?.GetValue<string>() ?? Localizer.Get(StringKeys.ImmediateNoValue));

            var values = await ReadVariablesAsync(stop.Client, local.ScopeReference, mutation.Token).ConfigureAwait(false);
            if (!IsCurrentAssignment(stop, context)) return InterruptedAssignment();
            var updated = values.SingleOrDefault(variable => variable.Name == local.AdapterName);
            return updated is null
                ? new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateNoValue))
                : new ReplEvaluation(true, VbDisplay.Value(updated.Value));
        }
        catch (OperationCanceledException) when (mutation.IsCancellationRequested)
        {
            var message = Localizer.Get(StringKeys.ImmediateAssignmentUncertain);
            var stopped = await StopTimedOutExecutionAsync(stop, context, message).ConfigureAwait(false);
            return stopped ? new ReplEvaluation(false, message) : InterruptedAssignment();
        }
    }
}
