using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Basalt.Mcp.Protocol;

/// <summary>
/// One JSON message per line on standard input and output: how Claude Code,
/// Claude Desktop, Codex and the editors start a local server.
///
/// Requests run at the same time, so a build does not hold back a hover, and a
/// cancellation can arrive while its request is still running.
/// </summary>
internal sealed class StdioTransport(McpDispatcher dispatcher, Action<string> log)
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>Serves until the client closes the input, which is how it says goodbye.</summary>
    public async Task RunAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(input, encoding);
        await using var writer = new StreamWriter(output, encoding) { AutoFlush = false, NewLine = "\n" };

        var active = new ConcurrentDictionary<Task, byte>();

        while (await ReadLineAsync(reader, ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonNode? message;

            try
            {
                message = JsonNode.Parse(line, documentOptions: McpProtocol.ReadOptions);
            }
            catch (JsonException)
            {
                await WriteAsync(writer,
                    McpProtocol.Error(null, McpProtocol.ParseError, "Parse error"), ct).ConfigureAwait(false);
                continue;
            }

            if (TryCancel(message)) continue;

            var requests = Register(message, stopping.Token);
            var work = Task.Run(() => AnswerAsync(message, requests, writer, stopping.Token), CancellationToken.None);

            active[work] = 0;
            _ = work.ContinueWith(finished => active.TryRemove(finished, out _), TaskScheduler.Default);
        }

        // Nobody is left to read an answer: a build still running is stopped, not finished.
        await stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(active.Keys).ConfigureAwait(false);
    }

    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes a request cancellable before the next line is read. Doing it when
    /// the work starts would lose a cancellation that follows immediately.
    /// </summary>
    private CancellationTokenSource Register(JsonNode? message, CancellationToken stopping)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);

        if (message is JsonObject request && request["id"] is { } id)
            _running[id.ToJsonString()] = cancellation;

        return cancellation;
    }

    private bool TryCancel(JsonNode? message)
    {
        if (message is not JsonObject notification
            || McpProtocol.Text(notification["method"]) != "notifications/cancelled") return false;

        if ((notification["params"] as JsonObject)?["requestId"] is { } id
            && _running.TryGetValue(id.ToJsonString(), out var cancellation))
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* It finished at this very moment. */ }
        }

        return true;
    }

    private async Task AnswerAsync(
        JsonNode? message, CancellationTokenSource cancellation, StreamWriter writer, CancellationToken stopping)
    {
        try
        {
            var reply = message is JsonArray batch
                ? await AnswerBatchAsync(batch, writer, cancellation.Token).ConfigureAwait(false)
                : (await dispatcher.HandleAsync(message, Notify, cancellation.Token).ConfigureAwait(false))?.Body;

            if (reply is not null) await WriteAsync(writer, reply, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A cancelled request gets no answer.
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            log($"The client stopped reading: {error.Message}");
        }
        catch (Exception error)
        {
            // One answer that cannot be written must not end the others at shutdown.
            log($"A request failed: {error}");
        }
        finally
        {
            if (message is JsonObject request && request["id"] is { } id)
                _running.TryRemove(new(id.ToJsonString(), cancellation));

            cancellation.Dispose();
        }

        Task Notify(JsonObject notification, CancellationToken ct) => WriteAsync(writer, notification, ct);
    }

    private async Task<JsonNode?> AnswerBatchAsync(JsonArray batch, StreamWriter writer, CancellationToken ct)
    {
        if (batch.Count == 0)
            return McpProtocol.Error(null, McpProtocol.InvalidRequest, "A batch must not be empty.");

        var replies = new JsonArray();

        foreach (var message in batch)
        {
            var reply = await dispatcher
                .HandleAsync(message, (notification, token) => WriteAsync(writer, notification, token), ct)
                .ConfigureAwait(false);

            if (reply is not null) replies.Add(reply.Body);
        }

        return replies.Count == 0 ? null : replies;
    }

    private async Task WriteAsync(StreamWriter writer, JsonNode message, CancellationToken ct)
    {
        var line = McpProtocol.Serialize(message);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // Not cancellable from here on: half a line would corrupt every message after it.
            await writer.WriteLineAsync(line).ConfigureAwait(false);
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
