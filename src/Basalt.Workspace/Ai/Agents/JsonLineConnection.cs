using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>How the lines of a connection are read.</summary>
internal enum JsonLineDialect
{
    /// <summary>JSON-RPC 2.0 with the "jsonrpc" member, which Agent Client Protocol agents expect.</summary>
    JsonRpc,

    /// <summary>JSON-RPC without the "jsonrpc" member, as `codex app-server` speaks it.</summary>
    JsonRpcWithoutVersion,

    /// <summary>Plain JSON objects, one per line, with no correlation: Claude Code's stream-json.</summary>
    Raw
}

/// <summary>The agent answered a request with an error.</summary>
internal sealed class AgentRpcException(int code, string message, JsonNode? data = null) : Exception(message)
{
    public int Code { get; } = code;

    public JsonNode? Data { get; } = data;
}

/// <summary>The program is gone or the connection was closed; the message says why, in words for the user.</summary>
internal sealed class AgentConnectionClosedException(string message) : IOException(message);

/// <summary>
/// Newline-delimited JSON with an agent: requests answered by id, notifications,
/// requests the agent makes of the IDE, and everything else handed over as it is.
///
/// Writes are serialised, the agent's error output is drained so it can never
/// block on a full pipe and its last lines are kept for error messages, a line
/// longer than <see cref="MaxLineBytes"/> ends the connection, and the program
/// leaving fails every request still waiting.
/// </summary>
internal sealed class JsonLineConnection : IAsyncDisposable
{
    public const int DefaultMaxLineBytes = 32 * 1024 * 1024;

    private const int ErrorTailLimit = 4096;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IAgentTransport _transport;
    private readonly JsonLineDialect _dialect;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _pending = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<string> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _errorTail = new();
    private long _nextId;
    private Task _readLoop = Task.CompletedTask;
    private Task _errorLoop = Task.CompletedTask;
    private string? _closedMessage;
    private bool _disposed;

    public JsonLineConnection(IAgentTransport transport, JsonLineDialect dialect, int maxLineBytes = DefaultMaxLineBytes)
    {
        _transport = transport;
        _dialect = dialect;
        MaxLineBytes = maxLineBytes;
    }

    public int MaxLineBytes { get; }

    /// <summary>Answers a request the agent made; throw <see cref="AgentRpcException"/> to answer with an error. Null answers "method not found".</summary>
    public Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? RequestHandler { get; set; }

    public Action<string, JsonNode?>? NotificationHandler { get; set; }

    /// <summary>Lines that are JSON objects but not JSON-RPC; all of them in <see cref="JsonLineDialect.Raw"/>.</summary>
    public Action<JsonObject>? OtherMessageHandler { get; set; }

    /// <summary>Text that must never reach an error message, such as a token.</summary>
    public IReadOnlyCollection<string> Secrets { get; set; } = [];

    /// <summary>Completes with the message to show when the connection ends for any reason.</summary>
    public Task<string> Closed => _closed.Task;

    public bool IsClosed => _closed.Task.IsCompleted;

    public string ErrorTail
    {
        get
        {
            lock (_gate) return Redact(_errorTail.ToString().Trim());
        }
    }

    public void Start()
    {
        _readLoop = Task.Run(ReadLoopAsync);
        if (_transport.Error is { } error) _errorLoop = Task.Run(() => DrainErrorAsync(error));
    }

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        var id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (_closedMessage is { } message) throw new AgentConnectionClosedException(message);
            _pending[id] = waiter;
        }

        var request = new JsonObject { ["id"] = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), ["method"] = method };
        if (parameters is not null) request["params"] = parameters;

        try
        {
            await WriteAsync(WithVersion(request), cancellation).ConfigureAwait(false);
            return await waiter.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _pending.Remove(id);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        var notification = new JsonObject { ["method"] = method };
        if (parameters is not null) notification["params"] = parameters;

        return WriteAsync(WithVersion(notification), cancellation);
    }

    /// <summary>Writes one object as a line, as it is.</summary>
    public async Task WriteAsync(JsonObject message, CancellationToken cancellation)
    {
        var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");

        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);

        try
        {
            lock (_gate)
            {
                if (_closedMessage is { } closed) throw new AgentConnectionClosedException(closed);
            }

            await _transport.Input.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            await _transport.Input.FlushAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new AgentConnectionClosedException(ClosedMessage() ?? Localizer.Get(StringKeys.AgentSessionConnectionClosed));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private JsonObject WithVersion(JsonObject message)
    {
        if (_dialect != JsonLineDialect.JsonRpc) return message;

        var versioned = new JsonObject { ["jsonrpc"] = "2.0" };

        foreach (var (name, value) in message.ToList())
        {
            message.Remove(name);
            versioned[name] = value;
        }

        return versioned;
    }

    private async Task ReadLoopAsync()
    {
        var reader = new LineReader(_transport.Output, MaxLineBytes);
        string? failure = null;

        try
        {
            while (await reader.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                var message = Parse(line);
                if (message is not null) Dispatch(message);
            }
        }
        catch (LineTooLongException)
        {
            failure = Localizer.Get(StringKeys.AgentSessionLineTooLong, MaxLineBytes / (1024 * 1024));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The stream ended under us: the same as the program leaving.
        }

        failure ??= await DescribeExitAsync().ConfigureAwait(false);
        Close(failure);
    }

    private static JsonObject? Parse(byte[] line)
    {
        if (line.Length == 0) return null;

        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            // A banner or a log line on the output: not a message.
            return null;
        }
    }

    private void Dispatch(JsonObject message)
    {
        if (_dialect == JsonLineDialect.Raw)
        {
            Notify(() => OtherMessageHandler?.Invoke(message));
            return;
        }

        var method = message.Text("method");
        var id = message.Get("id");

        if (method is not null && id is not null)
        {
            _ = AnswerRequestAsync(id.Copy()!, method, message.Get("params").Copy());
            return;
        }

        if (method is not null)
        {
            var parameters = message.Get("params");
            Notify(() => NotificationHandler?.Invoke(method, parameters));
            return;
        }

        if (id is not null && (message.ContainsKey("result") || message.ContainsKey("error")))
        {
            Complete(id.AsIdentifier(), message);
            return;
        }

        Notify(() => OtherMessageHandler?.Invoke(message));
    }

    /// <summary>A handler that throws must not end the connection: the next line is still good.</summary>
    private static void Notify(Action handler)
    {
        try
        {
            handler();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Dropped on purpose: what a message carried is unknown, and logging it could leak a token.
        }
    }

    private void Complete(string? id, JsonObject message)
    {
        TaskCompletionSource<JsonNode?>? waiter;

        lock (_gate)
        {
            if (id is null || !_pending.TryGetValue(id, out waiter)) return;
        }

        if (message.Get("error") is JsonObject error)
        {
            var code = (int)(error.Number("code") ?? -32603);
            waiter.TrySetException(new AgentRpcException(code, error.Text("message") ?? "", error.Get("data").Copy()));
            return;
        }

        waiter.TrySetResult(message.Get("result").Copy());
    }

    private async Task AnswerRequestAsync(JsonNode id, string method, JsonNode? parameters)
    {
        JsonObject answer;

        try
        {
            var handler = RequestHandler;

            if (handler is null) throw new AgentRpcException(-32601, $"Method not found: {method}");

            var result = await handler(method, parameters, _lifetime.Token).ConfigureAwait(false);
            answer = new JsonObject { ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (AgentRpcException ex)
        {
            answer = ErrorAnswer(id, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            answer = ErrorAnswer(id, -32603, ex.Message);
        }

        try
        {
            await WriteAsync(WithVersion(answer), _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AgentConnectionClosedException or OperationCanceledException)
        {
            // The agent left before it heard the answer.
        }
    }

    private static JsonObject ErrorAnswer(JsonNode id, int code, string message) => new()
    {
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private async Task DrainErrorAsync(Stream error)
    {
        var buffer = new byte[4096];
        var decoder = Utf8.GetDecoder();
        var characters = new char[Utf8.GetMaxCharCount(buffer.Length)];

        try
        {
            while (true)
            {
                var read = await error.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                if (read == 0) return;

                var count = decoder.GetChars(buffer, 0, read, characters, 0);

                lock (_gate)
                {
                    _errorTail.Append(characters, 0, count);
                    if (_errorTail.Length > ErrorTailLimit) _errorTail.Remove(0, _errorTail.Length - ErrorTailLimit);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Nothing more will come.
        }
    }

    /// <summary>Why the program is gone: its exit code and the last thing it said.</summary>
    private async Task<string> DescribeExitAsync()
    {
        var finished = await Task.WhenAny(_transport.Exited, Task.Delay(1500)).ConfigureAwait(false);
        var code = finished == _transport.Exited ? await _transport.Exited.ConfigureAwait(false) : null;

        await Task.WhenAny(_errorLoop, Task.Delay(500)).ConfigureAwait(false);

        var head = code is { } exitCode
            ? Localizer.Get(StringKeys.AgentSessionStopped, exitCode)
            : Localizer.Get(StringKeys.AgentSessionDisconnected);

        var tail = ErrorTail;

        return tail.Length == 0 ? head : $"{head} {Localizer.Get(StringKeys.AgentSessionSaid, tail)}";
    }

    private void Close(string message)
    {
        List<TaskCompletionSource<JsonNode?>> waiting;

        lock (_gate)
        {
            if (_closedMessage is not null) return;

            _closedMessage = message;
            waiting = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var waiter in waiting) waiter.TrySetException(new AgentConnectionClosedException(message));

        _closed.TrySetResult(message);
    }

    private string? ClosedMessage()
    {
        lock (_gate) return _closedMessage;
    }

    private string Redact(string text)
    {
        foreach (var secret in Secrets)
        {
            if (secret.Length > 0) text = text.Replace(secret, "***", StringComparison.Ordinal);
        }

        return text;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        Close(Localizer.Get(StringKeys.AgentSessionConnectionClosed));
        await _transport.DisposeAsync().ConfigureAwait(false);
        await _lifetime.CancelAsync().ConfigureAwait(false);

        await Task.WhenAny(Task.WhenAll(_readLoop, _errorLoop), Task.Delay(2000)).ConfigureAwait(false);

        _lifetime.Dispose();
        _writeGate.Dispose();
    }

    private sealed class LineTooLongException : Exception;

    /// <summary>Splits a byte stream at newlines without ever holding more than the limit.</summary>
    private sealed class LineReader(Stream stream, int maxBytes)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private readonly ArrayBufferWriter<byte> _line = new();
        private int _start;
        private int _end;

        public async Task<byte[]?> ReadLineAsync(CancellationToken cancellation)
        {
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer, cancellation).ConfigureAwait(false);

                    if (_end == 0) return TakeRest();
                }

                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                var stop = newline < 0 ? _end : newline;

                Append(_buffer.AsSpan(_start, stop - _start));
                _start = newline < 0 ? _end : newline + 1;

                if (newline >= 0) return Take();
            }
        }

        private void Append(ReadOnlySpan<byte> bytes)
        {
            if (_line.WrittenCount + bytes.Length > maxBytes) throw new LineTooLongException();

            _line.Write(bytes);
        }

        private byte[] Take()
        {
            var bytes = _line.WrittenSpan;
            if (bytes.Length > 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];

            var line = bytes.ToArray();
            _line.ResetWrittenCount();

            return line;
        }

        /// <summary>The last line of a stream that does not end with a newline, or null at the end.</summary>
        private byte[]? TakeRest() => _line.WrittenCount == 0 ? null : Take();
    }
}
