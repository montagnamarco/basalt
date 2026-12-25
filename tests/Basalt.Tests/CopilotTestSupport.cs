using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Basalt.Workspace.Ai.Copilot;

namespace Basalt.Tests;

/// <summary>
/// One direction of an in-memory pipe: what is written comes out of the other
/// end, in whatever pieces the writer chose, so a test can cut a frame anywhere.
/// </summary>
internal sealed class ChunkedPipe
{
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();

    public ChunkedPipe()
    {
        Reader = new ReadSide(_chunks.Reader);
        Writer = new WriteSide(_chunks.Writer);
    }

    public Stream Reader { get; }

    public Stream Writer { get; }

    public void Complete() => _chunks.Writer.TryComplete();

    private sealed class ReadSide(ChannelReader<byte[]> chunks) : Stream
    {
        private byte[] _current = [];
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await chunks.WaitToReadAsync(ct).ConfigureAwait(false)) return 0;

                if (chunks.TryRead(out var next))
                {
                    _current = next;
                    _offset = 0;
                }
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);

            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;

            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class WriteSide(ChannelWriter<byte[]> chunks) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (!chunks.TryWrite(buffer.ToArray())) throw new IOException("The pipe is closed.");

            return ValueTask.CompletedTask;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>A server that exists only as two pipes, for the client to talk to.</summary>
internal sealed class FakeCopilotTransport : ICopilotTransport
{
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ChunkedPipe ToServer { get; } = new();

    public ChunkedPipe FromServer { get; } = new();

    public bool Disposed { get; private set; }

    public Stream ReadFromServer => FromServer.Reader;

    public Stream WriteToServer => ToServer.Writer;

    public Task Exited => _exited.Task;

    /// <summary>The server dies: its output ends and the process is gone.</summary>
    public void Crash()
    {
        FromServer.Complete();
        _exited.TrySetResult();
    }

    public void Dispose()
    {
        Disposed = true;
        ToServer.Complete();
        FromServer.Complete();
        _exited.TrySetResult();
    }
}

/// <summary>
/// A scripted Copilot language server: answers the requests the client makes
/// and records everything it receives, and can speak first.
/// </summary>
internal sealed class FakeCopilotServer : IDisposable
{
    private readonly FakeCopilotTransport _transport;
    private readonly LspFrameReader _reader;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _outgoing = [];
    private readonly Lock _gate = new();
    private readonly Task _loop;
    private long _nextId = 1000;

    public FakeCopilotServer(FakeCopilotTransport transport)
    {
        _transport = transport;
        _reader = new LspFrameReader(transport.ToServer.Reader);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Everything received, in order: method and parameters.</summary>
    public List<(string Method, JsonNode? Params)> Received { get; } = [];

    /// <summary>The answer to a request, by method. A method with no entry is answered with an empty object.</summary>
    public Dictionary<string, Func<JsonNode?, JsonNode?>> Handlers { get; } = [];

    /// <summary>
    /// A method whose next request is answered only when the gate opens. The
    /// gate is used once, so the request after it is answered at once.
    /// </summary>
    public Dictionary<string, TaskCompletionSource> Gates { get; } = [];

    /// <summary>The size of the pieces replies are written in; 0 writes each frame whole.</summary>
    public int ChunkSize { get; set; }

    public IEnumerable<JsonNode?> ParamsOf(string method)
    {
        lock (_gate) return Received.Where(entry => entry.Method == method).Select(entry => entry.Params).ToList();
    }

    public void Notify(string method, JsonNode? parameters) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    /// <summary>Asks the client something and waits for its answer: the whole reply message.</summary>
    public Task<JsonNode?> AskClientAsync(string method, JsonNode? parameters)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate) _outgoing[id] = waiter;

        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });

        return waiter.Task;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _transport.Dispose();
    }

    private async Task RunAsync()
    {
        try
        {
            while (await _reader.ReadAsync(_stop.Token).ConfigureAwait(false) is { } body)
            {
                var message = (JsonObject)JsonNode.Parse(body)!;

                if (message["method"] is null)
                {
                    CompleteOutgoing(message);
                    continue;
                }

                // Recorded here, in the order the bytes arrived: handled on other tasks, they would race.
                lock (_gate) Received.Add((message["method"]!.GetValue<string>(), message["params"]?.DeepClone()));

                _ = Task.Run(() => HandleAsync(message));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    private void CompleteOutgoing(JsonObject message)
    {
        TaskCompletionSource<JsonNode?>? waiter;

        lock (_gate)
        {
            if (!_outgoing.Remove(message["id"]!.GetValue<long>(), out waiter)) return;
        }

        waiter.TrySetResult(message);
    }

    private async Task HandleAsync(JsonObject message)
    {
        var method = message["method"]!.GetValue<string>();
        var parameters = message["params"];

        if (message["id"] is null) return;

        if (RemoveGate(method) is { } gate) await gate.Task.ConfigureAwait(false);

        try
        {
            var result = Handlers.TryGetValue(method, out var handler) ? handler(parameters) : new JsonObject();

            Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = result });
        }
        catch (JsonRpcException ex)
        {
            Write(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = message["id"]!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message }
            });
        }
    }

    private TaskCompletionSource? RemoveGate(string method)
    {
        lock (_gate) return Gates.Remove(method, out var gate) ? gate : null;
    }

    private void Write(JsonObject message)
    {
        var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
        var frame = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n").Concat(payload).ToArray();

        lock (_gate)
        {
            if (ChunkSize <= 0)
            {
                _transport.FromServer.Writer.Write(frame, 0, frame.Length);
                return;
            }

            for (var offset = 0; offset < frame.Length; offset += ChunkSize)
                _transport.FromServer.Writer.Write(frame, offset, Math.Min(ChunkSize, frame.Length - offset));
        }
    }

    /// <summary>The usual replies of a signed-out or signed-in server.</summary>
    public static FakeCopilotServer Standard(FakeCopilotTransport transport, string status = "OK", string? user = "octocat")
    {
        var server = new FakeCopilotServer(transport);

        server.Handlers["initialize"] = _ => new JsonObject { ["capabilities"] = new JsonObject() };
        server.Handlers["checkStatus"] = _ => new JsonObject { ["status"] = status, ["user"] = user };

        return server;
    }
}
