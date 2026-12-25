using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>A stream of bytes from one writer to one reader, in memory, in the chunks the writer chose.</summary>
internal sealed class MemoryPipe
{
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();

    public Stream Reader { get; }

    public Stream Writer { get; }

    public MemoryPipe()
    {
        Reader = new PipeReader(_chunks.Reader);
        Writer = new PipeWriter(_chunks.Writer);
    }

    public void Complete() => _chunks.Writer.TryComplete();

    private sealed class PipeReader(ChannelReader<byte[]> chunks) : Stream
    {
        private byte[] _current = [];
        private int _offset;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset == _current.Length)
            {
                if (!await chunks.WaitToReadAsync(cancellationToken)) return 0;
                if (chunks.TryRead(out var next)) (_current, _offset) = (next, 0);
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;

            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PipeWriter(ChannelWriter<byte[]> chunks) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => chunks.TryWrite(buffer.AsSpan(offset, count).ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            chunks.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) chunks.TryComplete();
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// A program played by a test: it reads what the session writes, one JSON
/// message per line, and writes what it likes, in any chunks.
/// </summary>
internal sealed class FakeAgent
{
    private readonly MemoryPipe _fromAgent = new();
    private readonly MemoryPipe _toAgent = new();
    private readonly MemoryPipe _standardError = new();
    private readonly StreamReader _reader;
    private readonly List<JsonObject> _backlog = [];

    public FakeAgent()
    {
        _reader = new StreamReader(_toAgent.Reader, new UTF8Encoding(false));
        Transport = new StreamAgentTransport(_fromAgent.Reader, _toAgent.Writer, _standardError.Reader);
    }

    public IAgentTransport Transport { get; }

    /// <summary>When set, everything the agent says is cut into pieces of this many bytes.</summary>
    public int? ChunkSize { get; set; }

    public async Task<JsonObject> ReadAsync(TimeSpan? timeout = null)
    {
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
        var line = await _reader.ReadLineAsync(limit.Token) ?? throw new EndOfStreamException("The session closed its input.");

        return (JsonObject)JsonNode.Parse(line)!;
    }

    /// <summary>The next message with this method, skipping others.</summary>
    public async Task<JsonObject> ReadMethodAsync(string method)
    {
        while (true)
        {
            var message = await ReadAsync();
            if ((string?)message["method"] == method) return message;
        }
    }

    public async Task<JsonObject> ReadTypeAsync(string type)
    {
        while (true)
        {
            var message = await ReadAsync();
            if ((string?)message["type"] == type) return message;
        }
    }

    public void Send(JsonNode message) => SendText(message.ToJsonString() + "\n");

    public void SendText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var size = ChunkSize ?? bytes.Length;

        for (var start = 0; start < bytes.Length; start += size)
            _fromAgent.Writer.Write(bytes, start, Math.Min(size, bytes.Length - start));
    }

    public void Respond(JsonObject request, JsonNode? result) =>
        Send(new JsonObject { ["id"] = request["id"]!.DeepClone(), ["result"] = result ?? new JsonObject() });

    public void Fail(JsonObject request, int code, string message) =>
        Send(new JsonObject
        {
            ["id"] = request["id"]!.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        });

    public void Notify(string method, JsonNode? parameters) =>
        Send(new JsonObject { ["method"] = method, ["params"] = parameters });

    public void WriteError(string text) => _standardError.Writer.Write(Encoding.UTF8.GetBytes(text));

    /// <summary>The program dies: its output ends.</summary>
    public void Crash()
    {
        _standardError.Complete();
        _fromAgent.Complete();
    }
}

/// <summary>Just enough of Anthropic's API, on this machine, for the real `claude` program to talk to.</summary>
internal sealed class FakeAnthropicServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeAnthropicServer()
    {
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public List<(string Path, string? ApiKey, string? Authorization)> Requests { get; } = [];

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var header = new StringBuilder();
        var single = new byte[1];

        try
        {
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(single, _stop.Token) == 0) return;
                header.Append((char)single[0]);
            }

            var lines = header.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var path = lines[0].Split(' ')[1];
            string? Header(string name) => lines.Skip(1)
                .Select(line => line.Split(':', 2))
                .Where(parts => parts[0].Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(parts => parts[1].Trim())
                .FirstOrDefault();

            var length = int.Parse(Header("content-length") ?? "0");
            var body = new byte[length];
            for (var read = 0; read < length;) read += await stream.ReadAsync(body.AsMemory(read), _stop.Token);

            lock (Requests) Requests.Add((path, Header("x-api-key"), Header("authorization")));

            var isMessage = path.StartsWith("/v1/messages", StringComparison.Ordinal) && !path.Contains("count_tokens");
            var text = isMessage ? MessageStream() : "{}";
            var type = isMessage ? "text/event-stream" : "application/json";
            var bytes = Encoding.UTF8.GetBytes(text);

            var head = $"HTTP/1.1 200 OK\r\ncontent-type: {type}\r\ncontent-length: {bytes.Length}\r\nconnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
            await stream.WriteAsync(bytes, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The program hung up.
        }
    }

    private static string MessageStream()
    {
        string[] events =
        [
            """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"m","content":[],"stop_reason":null,"usage":{"input_tokens":3,"output_tokens":0}}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello from "}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"the fake API."}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":5}}""",
            """{"type":"message_stop"}"""
        ];

        return string.Concat(events.Select(json => $"event: {JsonNode.Parse(json)!["type"]}\ndata: {json}\n\n"));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
    }
}

internal static class AgentSessionTestExtensions
{
    public static async Task<List<AgentEvent>> CollectAsync(this IAgentSession session, string text, CancellationToken cancellation = default)
    {
        var events = new List<AgentEvent>();

        await foreach (var agentEvent in session.PromptAsync(new AgentPrompt(text), cancellation)) events.Add(agentEvent);

        return events;
    }

    /// <summary>Reads events until a permission request arrives, which it returns with what came before.</summary>
    public static async Task<(List<AgentEvent> Before, AgentPermissionRequest Request, IAsyncEnumerator<AgentEvent> Remaining)> UntilPermissionAsync(
        this IAgentSession session, string text, CancellationToken cancellation = default)
    {
        var enumerator = session.PromptAsync(new AgentPrompt(text), cancellation).GetAsyncEnumerator(cancellation);
        var before = new List<AgentEvent>();

        while (await enumerator.MoveNextAsync())
        {
            if (enumerator.Current is AgentPermissionRequest request) return (before, request, enumerator);
            before.Add(enumerator.Current);
        }

        throw new InvalidOperationException("The turn ended without a permission request.");
    }

    public static async Task<List<AgentEvent>> DrainAsync(this IAsyncEnumerator<AgentEvent> enumerator)
    {
        var events = new List<AgentEvent>();

        while (await enumerator.MoveNextAsync()) events.Add(enumerator.Current);

        return events;
    }
}
