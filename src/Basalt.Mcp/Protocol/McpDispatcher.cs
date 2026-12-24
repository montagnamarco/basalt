using System.Text.Json.Nodes;
using Basalt.Mcp.Tools;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Protocol;

/// <summary>
/// Answers JSON-RPC messages, whichever transport brought them.
///
/// Two generations of the protocol are in use. Clients up to 2025-11-25 open
/// with <c>initialize</c>; from 2026-07-28 there is no handshake and every
/// request states its revision. The request itself says which one applies, so
/// one process serves both without keeping a session.
/// </summary>
internal sealed class McpDispatcher(
    ToolCatalog tools, ResourceCatalog resources, PromptCatalog prompts, Action<string> log)
{
    /// <summary>How long a client may reuse a list. The lists only change with the server's options.</summary>
    private const int ListLifetimeMilliseconds = 300_000;

    private const string Instructions =
        "Tools for a Visual Basic .NET workspace (Basalt): files, compiler diagnostics, code navigation, "
      + "refactorings, Razor for Visual Basic, builds, tests, Git, NuGet and SQLite. Paths are relative to the "
      + "workspace root; lines and columns are 1-based. Start with workspace_info. Prefer find_symbol, "
      + "find_references and go_to_definition over text search for code. Refactoring tools return a diff and "
      + "write only when apply is true. After editing, call get_diagnostics. Tools that write, execute or use "
      + "the network appear only when the server was started with that permission.";

    public static string Version { get; } =
        typeof(McpDispatcher).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>
    /// The answer to one message, or null when it needs none: a notification,
    /// or a response to something this server never asked.
    /// </summary>
    public async Task<McpReply?> HandleAsync(JsonNode? message, McpNotificationSender? notify, CancellationToken ct)
    {
        if (message is not JsonObject request)
            return Refuse(null, McpProtocol.InvalidRequest, "A message must be a JSON object.");

        if (McpProtocol.Text(request["jsonrpc"]) != "2.0")
            return Refuse(null, McpProtocol.InvalidRequest, "jsonrpc must be \"2.0\".");

        var isResponse = request.ContainsKey("result") || request.ContainsKey("error");
        if (isResponse && !request.ContainsKey("method")) return null;

        if (McpProtocol.Text(request["method"]) is not { } method)
            return Refuse(null, McpProtocol.InvalidRequest, "method must be a string.");

        if (!request.ContainsKey("id")) return null;

        var id = request["id"];
        if (!IsValidId(id))
            return Refuse(null, McpProtocol.InvalidRequest, "id must be a string or an integer.");

        try
        {
            if (request["params"] is not (null or JsonObject))
                throw new McpException(McpProtocol.InvalidParams, "params must be an object.");

            var parameters = request["params"] as JsonObject ?? [];
            var isModern = UsesModernProtocol(method, request, parameters);
            var result = await AnswerAsync(method, parameters, isModern, notify, ct).ConfigureAwait(false);

            if (isModern) MarkComplete(result);

            return new McpReply(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id!.DeepClone(),
                ["result"] = result
            });
        }
        catch (McpException error)
        {
            return new McpReply(
                McpProtocol.Error(id, error.Code, error.Message, error.ErrorData?.DeepClone()), error.HttpStatus);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The details may name paths outside the workspace, so they stay in the log.
            log($"{method} failed: {error}");
            return new McpReply(McpProtocol.Error(id, McpProtocol.InternalError, "Internal error; see the server's log."));
        }
    }

    private static McpReply Refuse(JsonNode? id, int code, string message) =>
        new(McpProtocol.Error(id, code, message), HttpStatus: 400);

    private static bool IsValidId(JsonNode? id) =>
        McpProtocol.Text(id) is not null
        || (AiSchema.TryNumber(id) is { } number && number == Math.Floor(number));

    private static bool UsesModernProtocol(string method, JsonObject request, JsonObject parameters)
    {
        var version = McpProtocol.DeclaredVersion(request);

        if (version is null)
        {
            // Only the stateless revision has this method, so the version is missing rather than old.
            if (method == "server/discover")
            {
                throw new McpException(McpProtocol.InvalidParams,
                    $"_meta must contain {McpProtocol.VersionKey}.", httpStatus: 400);
            }

            return false;
        }

        if (version != McpProtocol.ModernVersion)
        {
            throw new McpException(McpProtocol.UnsupportedVersion, "Unsupported protocol version",
                new JsonObject
                {
                    ["supported"] = TextArray(McpProtocol.SupportedVersions),
                    ["requested"] = version
                },
                httpStatus: 400);
        }

        if (parameters["_meta"]![McpProtocol.ClientCapabilitiesKey] is not JsonObject)
        {
            throw new McpException(McpProtocol.InvalidParams,
                $"_meta must contain {McpProtocol.ClientCapabilitiesKey}.", httpStatus: 400);
        }

        return true;
    }

    private async Task<JsonObject> AnswerAsync(
        string method, JsonObject parameters, bool isModern, McpNotificationSender? notify, CancellationToken ct)
    {
        switch (method)
        {
            case "initialize" when !isModern:
                return Initialize(parameters);
            case "ping" when !isModern:
                return [];
            case "server/discover" when isModern:
                return Cacheable(Discover(), isModern, ListLifetimeMilliseconds);
            case "tools/list":
                return Cacheable(new JsonObject { ["tools"] = tools.Describe() }, isModern, ListLifetimeMilliseconds);
            case "tools/call":
                return await CallToolAsync(parameters, notify, ct).ConfigureAwait(false);
            case "resources/list":
                return Cacheable(new JsonObject { ["resources"] = ResourceCatalog.List() }, isModern, ListLifetimeMilliseconds);
            case "resources/templates/list":
                return Cacheable(new JsonObject { ["resourceTemplates"] = ResourceCatalog.ListTemplates() }, isModern, ListLifetimeMilliseconds);
            case "resources/read":
                // Files change under the server at any time, so nothing read may be reused.
                return Cacheable(await ReadResourceAsync(parameters, isModern, ct).ConfigureAwait(false), isModern, 0);
            case "prompts/list":
                return Cacheable(new JsonObject { ["prompts"] = PromptCatalog.List() }, isModern, ListLifetimeMilliseconds);
            case "prompts/get":
                return prompts.Get(RequiredText(parameters, "name"), parameters["arguments"] as JsonObject ?? []);
            case "completion/complete":
                return Complete(parameters, ct);
            default:
                throw new McpException(McpProtocol.MethodNotFound, $"Method not found: {method}",
                    httpStatus: isModern ? 404 : 200);
        }
    }

    private static JsonObject Initialize(JsonObject parameters)
    {
        var requested = McpProtocol.Text(parameters["protocolVersion"]);

        // An unknown revision is answered with the newest one that still has a
        // handshake; the client then decides whether it can speak it.
        var version = requested is not null && McpProtocol.LegacyVersions.Contains(requested)
            ? requested
            : McpProtocol.LegacyVersions[0];

        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = Capabilities(),
            ["serverInfo"] = ServerInfo(),
            ["instructions"] = Instructions
        };
    }

    private static JsonObject Discover() => new()
    {
        ["supportedVersions"] = TextArray(McpProtocol.SupportedVersions),
        ["capabilities"] = Capabilities(),
        ["instructions"] = Instructions
    };

    private static JsonObject Capabilities() => new()
    {
        ["tools"] = new JsonObject(),
        ["resources"] = new JsonObject(),
        ["prompts"] = new JsonObject(),
        ["completions"] = new JsonObject()
    };

    private static JsonObject ServerInfo() => new()
    {
        ["name"] = "basalt",
        ["title"] = "Basalt",
        ["version"] = Version
    };

    private static JsonObject Cacheable(JsonObject result, bool isModern, int lifetimeMilliseconds)
    {
        if (!isModern) return result;

        result["ttlMs"] = lifetimeMilliseconds;

        // Everything describes one person's working copy.
        result["cacheScope"] = "private";
        return result;
    }

    private static void MarkComplete(JsonObject result)
    {
        result["resultType"] = "complete";
        result["_meta"] = new JsonObject { [McpProtocol.ServerInfoKey] = ServerInfo() };
    }

    private async Task<JsonObject> CallToolAsync(
        JsonObject parameters, McpNotificationSender? notify, CancellationToken ct)
    {
        var name = RequiredText(parameters, "name");

        var tool = tools.Find(name)
            ?? throw new McpException(McpProtocol.InvalidParams, tools.ExplainMissing(name));

        if (parameters["arguments"] is not (null or JsonObject))
            throw new McpException(McpProtocol.InvalidParams, "arguments must be an object.");

        var arguments = parameters["arguments"] as JsonObject ?? [];
        var progress = ProgressReporter.For(parameters, notify, ct);
        var result = await tools.CallAsync(tool, arguments, progress, ct).ConfigureAwait(false);

        return result.ToJson();
    }

    private async Task<JsonObject> ReadResourceAsync(JsonObject parameters, bool isModern, CancellationToken ct)
    {
        var uri = RequiredText(parameters, "uri");

        return await resources.ReadAsync(uri, ct).ConfigureAwait(false)
            ?? throw new McpException(
                isModern ? McpProtocol.InvalidParams : McpProtocol.LegacyResourceNotFound,
                "Resource not found",
                new JsonObject { ["uri"] = uri });
    }

    private JsonObject Complete(JsonObject parameters, CancellationToken ct)
    {
        const int maxValues = 100;

        if (parameters["ref"] is not JsonObject || parameters["argument"] is not JsonObject argument)
            throw new McpException(McpProtocol.InvalidParams, "ref and argument are required.");

        // Every prompt and resource template takes the same one argument: a file's path.
        var matches = McpProtocol.Text(argument["name"]) == "path"
            ? resources.MatchingPaths(McpProtocol.Text(argument["value"]) ?? "", maxValues + 1, ct)
            : [];

        return new JsonObject
        {
            ["completion"] = new JsonObject
            {
                ["values"] = TextArray(matches.Take(maxValues)),
                ["hasMore"] = matches.Count > maxValues
            }
        };
    }

    private static string RequiredText(JsonObject parameters, string name) =>
        McpProtocol.Text(parameters[name])
        ?? throw new McpException(McpProtocol.InvalidParams, $"{name} is required and must be a string.");

    private static JsonArray TextArray(IEnumerable<string> values) =>
        new([.. values.Select(value => (JsonNode)JsonValue.Create(value)!)]);
}
