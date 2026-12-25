using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>An error reply of a JSON-RPC peer, or one this side sends back.</summary>
public sealed class JsonRpcException(int code, string message, JsonNode? detail = null) : Exception(message)
{
    /// <summary>Method not found: what an unknown server request is answered with.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>The request was cancelled by the client.</summary>
    public const int RequestCancelled = -32800;

    /// <summary>The server dropped the request because a newer one replaced it.</summary>
    public const int ServerCancelled = -32802;

    /// <summary>The JSON-RPC error code.</summary>
    public int Code { get; } = code;

    /// <summary>Whatever else the peer attached.</summary>
    public JsonNode? Detail { get; } = detail;
}

/// <summary>
/// Reads Content-Length framed messages, the framing every Language Server
/// Protocol peer uses.
///
/// A frame may arrive in any number of pieces (a pipe returns whatever it has,
/// a header can be cut anywhere), so the bytes read so far are kept until a
/// whole frame is there. The debug adapter client reads its header a byte at
/// a time instead, which is only acceptable for a protocol that talks seldom.
/// </summary>
internal sealed class LspFrameReader(Stream input)
{
    private const int MaximumHeaderBytes = 16 * 1024;
    private const int MaximumBodyBytes = 64 * 1024 * 1024;

    private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();

    private byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    /// <summary>The next message body, or null when the stream ended between frames.</summary>
    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        var headerLength = await FillUntilHeaderAsync(ct).ConfigureAwait(false);

        if (headerLength < 0) return null;

        var contentLength = ParseContentLength(Encoding.ASCII.GetString(_buffer, _start, headerLength));

        _start += headerLength + HeaderEnd.Length;

        await FillAsync(contentLength, ct).ConfigureAwait(false);

        var body = Encoding.UTF8.GetString(_buffer, _start, contentLength);

        _start += contentLength;

        return body;
    }

    /// <summary>Reads until the blank line that ends the header; returns the header's length, or -1 at a clean end.</summary>
    private async Task<int> FillUntilHeaderAsync(CancellationToken ct)
    {
        while (true)
        {
            var found = _buffer.AsSpan(_start, _end - _start).IndexOf(HeaderEnd);

            if (found >= 0) return found;

            if (_end - _start > MaximumHeaderBytes)
                throw new InvalidDataException("The header of a message is too long.");

            var before = _end - _start;

            if (!await ReadMoreAsync(ct).ConfigureAwait(false))
            {
                if (before == 0) return -1;

                throw new EndOfStreamException("The stream ended inside a header.");
            }
        }
    }

    private async Task FillAsync(int count, CancellationToken ct)
    {
        while (_end - _start < count)
        {
            if (!await ReadMoreAsync(ct).ConfigureAwait(false))
                throw new EndOfStreamException("The stream ended inside a message.");
        }
    }

    private async Task<bool> ReadMoreAsync(CancellationToken ct)
    {
        // Slide what is left to the front before the buffer grows, so a long conversation never creeps along it.
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }

        if (_end == _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);

        var read = await input.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);

        _end += read;

        return read > 0;
    }

    private static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');

            if (colon < 0 || !line.AsSpan(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            if (int.TryParse(line.AsSpan(colon + 1).Trim(), out var length) && length is >= 0 and <= MaximumBodyBytes)
                return length;

            throw new InvalidDataException("The Content-Length of a message is not usable.");
        }

        throw new InvalidDataException("A message has no Content-Length.");
    }
}

/// <summary>
/// A JSON-RPC 2.0 connection over two streams: requests with replies matched
/// by id, notifications, and requests from the other side.
///
/// Requests from the server are answered on their own task so a slow answer
/// (a message waiting for the user) never stops the reading loop, which must
/// keep draining the pipe or the server blocks on a full buffer. Notifications
/// are delivered in order from the reading loop itself.
/// </summary>
internal sealed class JsonRpcConnection : IDisposable
{
    private readonly LspFrameReader _reader;
    private readonly Stream _output;
    private readonly Func<string, JsonNode?, CancellationToken, Task<JsonNode?>> _requestHandler;
    private readonly Action<string, JsonNode?> _notificationHandler;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = [];
    private readonly Lock _pendingGate = new();
    private readonly CancellationTokenSource _lifetime = new();

    private long _nextId;

    public JsonRpcConnection(
        Stream input,
        Stream output,
        Func<string, JsonNode?, CancellationToken, Task<JsonNode?>> requestHandler,
        Action<string, JsonNode?> notificationHandler)
    {
        _reader = new LspFrameReader(input);
        _output = output;
        _requestHandler = requestHandler;
        _notificationHandler = notificationHandler;
    }

    /// <summary>Completes when the input ended or broke.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>Starts reading.</summary>
    public void Start() => Completion = Task.Run(() => ReadLoopAsync(_lifetime.Token));

    public void Dispose()
    {
        _lifetime.Cancel();
        FailPending(new ObjectDisposedException(nameof(JsonRpcConnection)));
    }

    /// <summary>Sends a request and waits for its result; cancelling tells the peer to stop.</summary>
    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pendingGate) _pending[id] = waiter;

        await using var registration = ct.Register(() =>
        {
            lock (_pendingGate) _pending.Remove(id);

            waiter.TrySetCanceled(ct);

            // Fire and forget: the answer is already abandoned, the peer only saves the work.
            _ = CancelQuietlyAsync(id);
        });

        try
        {
            await WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters
            }).ConfigureAwait(false);
        }
        catch
        {
            lock (_pendingGate) _pending.Remove(id);

            throw;
        }

        return await waiter.Task.ConfigureAwait(false);
    }

    private async Task CancelQuietlyAsync(long id)
    {
        try
        {
            await NotifyAsync("$/cancelRequest", new JsonObject { ["id"] = id }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The connection is gone, and with it the request being cancelled.
        }
    }

    /// <summary>Sends a notification.</summary>
    public Task NotifyAsync(string method, JsonNode? parameters) =>
        WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters
        });

    private async Task WriteAsync(JsonObject message)
    {
        var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");

        // One frame at a time: two writers interleaving would corrupt both.
        await _writeGate.WaitAsync().ConfigureAwait(false);

        try
        {
            await _output.WriteAsync(header).ConfigureAwait(false);
            await _output.WriteAsync(payload).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var body = await _reader.ReadAsync(ct).ConfigureAwait(false);

                if (body is null) break;

                DispatchSafely(body);
            }

            FailPending(new IOException("The language server closed the connection."));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
                                      or InvalidDataException or JsonException)
        {
            FailPending(new IOException("The language server connection broke.", ex));
        }
    }

    /// <summary>One message that is not shaped as expected is skipped: it must not end the reading of all the others.</summary>
    private void DispatchSafely(string body)
    {
        try
        {
            Dispatch(body);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Not JSON, a field of another type than the protocol says, or a listener that failed on it.
        }
    }

    private void Dispatch(string body)
    {
        var message = JsonNode.Parse(body) as JsonObject;

        if (message is null) return;

        var method = message["method"]?.GetValue<string>();
        var id = message["id"];

        if (method is null)
        {
            if (id is not null) Complete(id, message);

            return;
        }

        if (id is null)
        {
            _notificationHandler(method, message["params"]);
            return;
        }

        var parameters = message["params"];

        _ = Task.Run(() => AnswerAsync(id.DeepClone(), method, parameters, _lifetime.Token));
    }

    private void Complete(JsonNode id, JsonObject message)
    {
        if (!TryReadId(id, out var number)) return;

        TaskCompletionSource<JsonNode?>? waiter;

        lock (_pendingGate)
        {
            if (!_pending.Remove(number, out waiter)) return;
        }

        if (message["error"] is JsonObject error)
        {
            // Read without trusting the types: the request has been taken off the list, so nobody else would answer it.
            var code = error["code"] is JsonValue codeValue && codeValue.TryGetValue(out int number32) ? number32 : 0;
            var text = error["message"] is JsonValue textValue && textValue.TryGetValue(out string? said) ? said : "";

            waiter.TrySetException(new JsonRpcException(code, text, error["data"]?.DeepClone()));
            return;
        }

        waiter.TrySetResult(message["result"]);
    }

    private static bool TryReadId(JsonNode id, out long number)
    {
        number = 0;

        return id is JsonValue value && value.TryGetValue(out number);
    }

    private async Task AnswerAsync(JsonNode id, string method, JsonNode? parameters, CancellationToken ct)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };

        try
        {
            reply["result"] = await _requestHandler(method, parameters, ct).ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            reply["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await WriteAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The server went away before it read the answer.
        }
    }

    private void FailPending(Exception reason)
    {
        List<TaskCompletionSource<JsonNode?>> waiters;

        lock (_pendingGate)
        {
            waiters = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var waiter in waiters) waiter.TrySetException(reason);
    }
}
