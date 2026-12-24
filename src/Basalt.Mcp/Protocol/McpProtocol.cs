using System.Text.Json;
using System.Text.Json.Nodes;

namespace Basalt.Mcp.Protocol;

/// <summary>The names and numbers of the Model Context Protocol, in one place.</summary>
internal static class McpProtocol
{
    /// <summary>The stateless revision: every request carries its version in <c>_meta</c>.</summary>
    public const string ModernVersion = "2026-07-28";

    /// <summary>The revisions that open with <c>initialize</c>, newest first.</summary>
    public static IReadOnlyList<string> LegacyVersions { get; } =
        ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>The only revision in which one message may be an array of messages.</summary>
    public const string BatchingVersion = "2025-03-26";

    public static IReadOnlyList<string> SupportedVersions { get; } = [ModernVersion, .. LegacyVersions];

    public const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    public const string ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    public const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int LegacyResourceNotFound = -32002;
    public const int HeaderMismatch = -32020;
    public const int UnsupportedVersion = -32022;

    /// <summary>
    /// The revision a request declares, or null for one from a client that
    /// uses the <c>initialize</c> handshake.
    /// </summary>
    public static string? DeclaredVersion(JsonObject request) =>
        request["params"] is JsonObject parameters && parameters["_meta"] is JsonObject meta
            ? Text(meta[VersionKey])
            : null;

    /// <summary>A JSON string's value, or null for anything that is not a string.</summary>
    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data;

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = error
        };
    }

    /// <summary>
    /// Duplicate keys are refused: a proxy that checks the first of two names
    /// and a server that runs the second would disagree about the call.
    /// </summary>
    public static JsonDocumentOptions ReadOptions { get; } = new() { AllowDuplicateProperties = false };

    /// <summary>One line of JSON: both transports delimit messages by newlines.</summary>
    public static string Serialize(JsonNode message) => message.ToJsonString(SerializerOptions);

    // Relaxed, because the default writer escapes every quote and accented
    // letter as \uXXXX, which a model pays for in tokens. The output is never
    // embedded in HTML.
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>A failure of the protocol itself, answered with a JSON-RPC error.</summary>
internal sealed class McpException(int code, string message, JsonNode? errorData = null, int httpStatus = 200)
    : Exception(message)
{
    public int Code { get; } = code;

    public JsonNode? ErrorData { get; } = errorData;

    /// <summary>The status the HTTP transport gives the answer; stdio has none.</summary>
    public int HttpStatus { get; } = httpStatus;
}

/// <summary>The answer to one request, with the status HTTP gives it.</summary>
internal sealed record McpReply(JsonObject Body, int HttpStatus = 200);

/// <summary>Sends a notification that belongs to a request still being answered.</summary>
internal delegate Task McpNotificationSender(JsonObject notification, CancellationToken ct);
