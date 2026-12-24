using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Basalt.Mcp.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Basalt.Mcp.Protocol;

/// <summary>
/// The Streamable HTTP transport, for clients that reach the server by URL:
/// Claude's and OpenAI's hosted connectors, Codex and Claude Code with a URL.
///
/// Stateless: there is no session to keep, so GET and DELETE, which only serve
/// sessions, are answered 405 as the protocol provides.
/// </summary>
internal sealed class HttpTransport(McpDispatcher dispatcher, McpServerOptions options, Action<string> log)
{
    public const string EndpointPath = "/mcp";

    /// <summary>Room for an edit of several large files; more than that is not a tool call.</summary>
    private const long MaxRequestBytes = 16 * 1024 * 1024;

    /// <summary>
    /// How often a silent stream shows it is alive. A build, or a user reading
    /// a diff, takes longer than HTTP clients and proxies wait for a byte.
    /// </summary>
    internal TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(15);

    private readonly byte[]? _tokenHash =
        options.Token is { } token ? SHA256.HashData(Encoding.UTF8.GetBytes(token)) : null;

    private readonly OAuthServer? _oauth =
        options.PublicUrl is { } publicUrl ? new OAuthServer(publicUrl, EndpointPath, options.Token!) : null;

    public WebApplication Build()
    {
        // The empty builder: the others read appsettings.json from the current
        // folder, which is the user's project and may name endpoints of its
        // own, and take over Ctrl+C, which inside the IDE is not theirs.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());

        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
            kestrel.AddServerHeader = false;

            if (options.HttpHost == "localhost") kestrel.ListenLocalhost(options.HttpPort);
            else kestrel.Listen(IPAddress.Parse(options.HttpHost), options.HttpPort);
        });

        var application = builder.Build();
        application.Run(HandleAsync);
        return application;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await using var application = Build();
        await application.StartAsync(ct).ConfigureAwait(false);
        log($"Listening on http://{options.HttpHost}:{options.HttpPort}{EndpointPath}");
        await application.WaitForShutdownAsync(ct).ConfigureAwait(false);
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;

        // The answers are for a model: inside the IDE the user's own number format would reach it.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        // A web page can make a browser call a local server, directly or by
        // pointing its own name at 127.0.0.1. The name it used and the page it
        // came from give both away.
        if (!IsAllowedHost(request.Host))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Ahead of the origin check: a browser sends one with the sign-in form,
        // and what is answered here either is public or needs the owner's token.
        if (_oauth is not null && await _oauth.TryHandleAsync(context).ConfigureAwait(false)) return;

        if (!IsAllowedOrigin(request, out var origin))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (origin is not null) AllowOrigin(response, origin);

        if (request.Path != EndpointPath)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (HttpMethods.IsOptions(request.Method) && origin is not null)
        {
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (!IsAuthorized(request))
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            response.Headers.WWWAuthenticate = _oauth?.Challenge ?? "Bearer";
            return;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "POST";
            return;
        }

        if (!request.HasJsonContentType())
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        await AnswerAsync(context).ConfigureAwait(false);
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        JsonNode? message;

        try
        {
            message = await JsonNode
                .ParseAsync(context.Request.Body, documentOptions: McpProtocol.ReadOptions, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (BadHttpRequestException error)
        {
            context.Response.StatusCode = error.StatusCode;
            return;
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context.Response,
                new McpReply(McpProtocol.Error(null, McpProtocol.ParseError, "Parse error"), 400), ct).ConfigureAwait(false);
            return;
        }

        var stream = new EventStream(context, KeepAliveInterval);

        try
        {
            if (message is JsonArray batch)
            {
                await AnswerBatchAsync(context, batch, ct).ConfigureAwait(false);
                return;
            }

            if (CheckHeaders(context.Request.Headers, message) is { } mismatch)
            {
                await WriteJsonAsync(context.Response, mismatch, ct).ConfigureAwait(false);
                return;
            }

            var answering = dispatcher.HandleAsync(message, stream.IsAccepted ? stream.SendAsync : null, ct);

            if (stream.IsAccepted) await stream.KeepAliveUntilAsync(answering, ct).ConfigureAwait(false);

            var reply = await answering.ConfigureAwait(false);

            if (reply is null) context.Response.StatusCode = StatusCodes.Status202Accepted;
            else if (stream.HasStarted) await stream.SendAsync(reply.Body, ct).ConfigureAwait(false);
            else await WriteJsonAsync(context.Response, reply, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Closing the connection is how an HTTP client cancels.
        }
    }

    private async Task AnswerBatchAsync(HttpContext context, JsonArray batch, CancellationToken ct)
    {
        var version = context.Request.Headers["MCP-Protocol-Version"].ToString();

        // The revision with batches had no version header, so its absence means that one.
        if (version is not ("" or McpProtocol.BatchingVersion) || batch.Count == 0)
        {
            var refusal = McpProtocol.Error(null, McpProtocol.InvalidRequest, "Batches are not supported here.");
            await WriteJsonAsync(context.Response, new McpReply(refusal, 400), ct).ConfigureAwait(false);
            return;
        }

        var replies = new JsonArray();

        foreach (var message in batch)
        {
            var reply = await dispatcher.HandleAsync(message, notify: null, ct).ConfigureAwait(false);
            if (reply is not null) replies.Add(reply.Body);
        }

        if (replies.Count == 0)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        await WriteTextAsync(context.Response, McpProtocol.Serialize(replies), 200, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The stateless revision repeats the version, the method and the name in
    /// headers for proxies to route by. They must say what the body says, or a
    /// proxy would allow one call and the server run another.
    /// </summary>
    internal static McpReply? CheckHeaders(IHeaderDictionary headers, JsonNode? message)
    {
        if (message is not JsonObject request) return null;

        var headerVersion = headers["MCP-Protocol-Version"].ToString();
        var bodyVersion = McpProtocol.DeclaredVersion(request);
        var id = request["id"];

        // A notification carries no version of its own.
        if (id is null) return null;

        if (bodyVersion is null)
        {
            if (headerVersion.Length == 0 || McpProtocol.LegacyVersions.Contains(headerVersion)) return null;

            return headerVersion == McpProtocol.ModernVersion
                ? Refuse(McpProtocol.InvalidParams, $"_meta must contain {McpProtocol.VersionKey}.")
                : Refuse(McpProtocol.InvalidRequest, "Unsupported MCP-Protocol-Version.");
        }

        if (headerVersion != bodyVersion) return Mismatch("MCP-Protocol-Version");

        // The dispatcher explains which versions there are.
        if (bodyVersion != McpProtocol.ModernVersion) return null;

        var method = McpProtocol.Text(request["method"]);
        if (Decode(headers["Mcp-Method"].ToString()) != method) return Mismatch("Mcp-Method");

        var nameProperty = method switch
        {
            "tools/call" or "prompts/get" => "name",
            "resources/read" => "uri",
            _ => null
        };

        if (nameProperty is null) return null;

        var name = McpProtocol.Text((request["params"] as JsonObject)?[nameProperty]);
        return Decode(headers["Mcp-Name"].ToString()) == name ? null : Mismatch("Mcp-Name");

        McpReply Mismatch(string header) =>
            Refuse(McpProtocol.HeaderMismatch, $"The {header} header is missing or does not match the request body.");

        McpReply Refuse(int code, string text) => new(McpProtocol.Error(id, code, text), 400);
    }

    /// <summary>A header value a client had to encode is sent as <c>=?base64?...?=</c>.</summary>
    private static string? Decode(string value)
    {
        const string prefix = "=?base64?";
        const string suffix = "?=";

        if (value.Length < prefix.Length + suffix.Length
            || !value.StartsWith(prefix, StringComparison.Ordinal)
            || !value.EndsWith(suffix, StringComparison.Ordinal)) return value;

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[prefix.Length..^suffix.Length]));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private bool IsAllowedHost(HostString host) =>
        options.AllowedHosts.Contains(host.Host, StringComparer.OrdinalIgnoreCase)
        || host.Host.Equals(options.HttpHost, StringComparison.OrdinalIgnoreCase)
        || (options.IsLoopback && host.Host is "localhost" or "127.0.0.1" or "[::1]");

    private bool IsAllowedOrigin(HttpRequest request, out string? origin)
    {
        origin = request.Headers.Origin.Count == 0 ? null : request.Headers.Origin.ToString();
        return origin is null || options.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }

    private static void AllowOrigin(HttpResponse response, string origin)
    {
        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.Vary = "Origin";
        response.Headers.AccessControlAllowMethods = "POST";
        response.Headers.AccessControlAllowHeaders =
            "Authorization, Content-Type, Accept, MCP-Protocol-Version, Mcp-Method, Mcp-Name";
    }

    private bool IsAuthorized(HttpRequest request)
    {
        if (_tokenHash is null) return true;

        const string scheme = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;

        // Hashes have one length, so the comparison says nothing about the token's.
        var presented = header[scheme.Length..].Trim();
        var isOwner = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), _tokenHash);

        return isOwner || _oauth?.Accepts(presented) == true;
    }

    private static Task WriteJsonAsync(HttpResponse response, McpReply reply, CancellationToken ct) =>
        WriteTextAsync(response, McpProtocol.Serialize(reply.Body), reply.HttpStatus, ct);

    private static Task WriteTextAsync(HttpResponse response, string json, int status, CancellationToken ct)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.WriteAsync(json, ct);
    }

    /// <summary>
    /// The event-stream form of an answer, opened by the first progress
    /// notification. A call that reports nothing is answered with plain JSON.
    /// </summary>
    private sealed class EventStream(HttpContext context, TimeSpan keepAliveInterval)
    {
        // Progress and signs of life come from different threads.
        private readonly SemaphoreSlim _writing = new(1, 1);

        public bool IsAccepted { get; } =
            context.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

        public bool HasStarted { get; private set; }

        public Task SendAsync(JsonObject message, CancellationToken ct) =>
            WriteAsync($"event: message\ndata: {McpProtocol.Serialize(message)}\n\n", ct);

        /// <summary>Sends comments, which clients skip, until the work is done.</summary>
        public async Task KeepAliveUntilAsync(Task work, CancellationToken ct)
        {
            while (await Task.WhenAny(work, Task.Delay(keepAliveInterval, ct)).ConfigureAwait(false) != work)
            {
                ct.ThrowIfCancellationRequested();
                await WriteAsync(": waiting\n\n", ct).ConfigureAwait(false);
            }
        }

        private async Task WriteAsync(string text, CancellationToken ct)
        {
            await _writing.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                if (!HasStarted)
                {
                    HasStarted = true;
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Headers.CacheControl = "no-store";
                }

                await context.Response.WriteAsync(text, ct).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writing.Release();
            }
        }
    }
}
