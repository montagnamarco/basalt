using System.Text.Json.Nodes;

namespace Basalt.Mcp.Protocol;

/// <summary>
/// Tells the client what a long call is doing, when the client asked to know.
///
/// It matters beyond courtesy: clients give up on a silent call (Codex after
/// 60 seconds by default), and several restart the clock on each notification.
/// </summary>
internal sealed class ProgressReporter
{
    /// <summary>A build prints hundreds of lines; one notification in this interval is enough.</summary>
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(500);

    private readonly JsonNode? _token;
    private readonly McpNotificationSender? _notify;
    private readonly CancellationToken _ct;
    private readonly Lock _gate = new();
    private DateTime _lastSentUtc = DateTime.MinValue;
    private int _step;
    private Task _pending = Task.CompletedTask;

    private ProgressReporter(JsonNode? token, McpNotificationSender? notify, CancellationToken ct)
    {
        _token = token;
        _notify = notify;
        _ct = ct;
    }

    public static ProgressReporter Silent { get; } = new(null, null, CancellationToken.None);

    public static ProgressReporter For(JsonObject parameters, McpNotificationSender? notify, CancellationToken ct)
    {
        var token = (parameters["_meta"] as JsonObject)?["progressToken"];

        return token is null || notify is null ? Silent : new ProgressReporter(token.DeepClone(), notify, ct);
    }

    public void Report(string message)
    {
        if (_token is null || _notify is null || string.IsNullOrWhiteSpace(message)) return;

        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (now - _lastSentUtc < MinimumInterval) return;

            _lastSentUtc = now;
            _step++;

            var notification = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/progress",
                ["params"] = new JsonObject
                {
                    ["progressToken"] = _token.DeepClone(),
                    ["progress"] = _step,
                    ["message"] = message.Trim()
                }
            };

            // Chained so notifications keep their order without blocking the work that reports.
            _pending = SendAfterAsync(_pending, notification);
        }
    }

    /// <summary>
    /// Waits for what was reported to be sent: a progress notification that
    /// arrives after its request was answered breaks the protocol.
    /// </summary>
    public Task FlushAsync()
    {
        lock (_gate) return _pending;
    }

    private async Task SendAfterAsync(Task previous, JsonObject notification)
    {
        await previous.ConfigureAwait(false);

        try
        {
            await _notify!(notification, _ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client has gone. The call itself finds out when it answers.
        }
    }
}
