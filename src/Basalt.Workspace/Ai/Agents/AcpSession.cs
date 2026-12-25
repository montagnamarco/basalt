using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>Reads a file as the editor sees it: path, first line (one-based), line count, then the text.</summary>
internal delegate Task<string> AgentFileReader(string path, int? line, int? limit, CancellationToken cancellation);

/// <param name="AgentName">What the user calls the agent, for messages.</param>
/// <param name="AutomaticAuthMethodId">An authentication method the agent drives by itself from the environment, such as an API key; any other sign-in is the user's.</param>
internal sealed record AcpSessionOptions(
    string AgentName,
    string WorkingDirectory,
    AgentMcpEndpoint? McpServer,
    string? ResumeId = null,
    AgentFileReader? ReadTextFile = null,
    string? AutomaticAuthMethodId = null,
    string ClientVersion = "1.0",
    TimeSpan? InterruptTimeout = null);

/// <summary>How an agent lets the user in: what to read or do, in the agent's own words.</summary>
internal sealed record AcpAuthMethod(string Id, string Name, string Description, bool IsDrivenByAgent);

/// <summary>
/// An agent that speaks Agent Client Protocol version 1 (GitHub Copilot with
/// `--acp --stdio`, Gemini with `--acp`): JSON-RPC 2.0 over standard input and
/// output.
///
/// Files are read through the IDE so the agent sees unsaved text. Writes and
/// terminals are not offered: changes go through the basalt MCP server where
/// the user reviews them, and an edit the agent makes itself arrives as a
/// permission to answer.
/// </summary>
internal sealed class AcpSession : AgentSessionBase
{
    private const int AuthRequiredCode = -32000;

    private readonly JsonLineConnection _connection;
    private readonly AcpSessionOptions _options;
    private readonly Dictionary<string, ToolState> _tools = [];
    private readonly object _gate = new();
    private IReadOnlyList<AcpAuthMethod> _authMethods = [];
    private IReadOnlyList<AgentModel> _models = [];
    private string? _modelConfigId;
    private bool _usesModelState;
    private string? _currentModel;
    private string? _sessionId;
    private bool _isInitialized;
    private bool _supportsLoad;
    private bool _supportsResume;
    private bool _supportsHttpMcp;
    private bool _noticeShown;
    private AgentTurn? _turn;

    public AcpSession(IAgentTransport transport, AcpSessionOptions options)
        : base(options.InterruptTimeout)
    {
        _options = options;
        _connection = new JsonLineConnection(transport, JsonLineDialect.JsonRpc)
        {
            RequestHandler = HandleRequestAsync,
            NotificationHandler = OnNotification,
            Secrets = options.McpServer is { } server ? [server.Token] : []
        };
    }

    /// <summary>The ways the agent says a user can sign in, as it described them.</summary>
    public IReadOnlyList<AcpAuthMethod> AuthMethods => _authMethods;

    /// <summary>Set when the agent cannot be given the basalt server, saying why.</summary>
    public string? McpNotice { get; private set; }

    protected override async Task<AgentSessionInfo> StartCoreAsync(CancellationToken cancellation)
    {
        if (!_isInitialized) await InitializeAsync(cancellation).ConfigureAwait(false);

        var opened = await OpenSessionAsync(cancellation).ConfigureAwait(false);
        ReadModels(opened);

        return new AgentSessionInfo(_sessionId, _models, _currentModel);
    }

    private async Task InitializeAsync(CancellationToken cancellation)
    {
        _connection.Start();
        _ = WatchForExitAsync();

        var capabilities = new JsonObject
        {
            ["fs"] = new JsonObject { ["readTextFile"] = _options.ReadTextFile is not null, ["writeTextFile"] = false },
            ["terminal"] = false
        };

        var clientInfo = new JsonObject { ["name"] = "basalt_ide", ["title"] = "Basalt", ["version"] = _options.ClientVersion };

        var response = await _connection.RequestAsync(
            "initialize",
            new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = capabilities, ["clientInfo"] = clientInfo },
            cancellation).ConfigureAwait(false);

        var version = response.Number("protocolVersion");

        if (version != 1)
            throw new InvalidOperationException(Localizer.Get(StringKeys.AgentSessionAcpVersion, _options.AgentName, version?.ToString() ?? "?"));

        var agent = response.Object("agentCapabilities");
        _supportsLoad = agent.Flag("loadSession");
        _supportsResume = agent.Object("sessionCapabilities").Get("resume") is not null;
        _supportsHttpMcp = agent.Object("mcpCapabilities").Flag("http");

        _authMethods = response.Items("authMethods")
            .Select(method => new AcpAuthMethod(
                method.Text("id") ?? "",
                method.Text("name") ?? "",
                method.Text("description") ?? "",
                method.Text("type") is null or "agent"))
            .ToList();

        _isInitialized = true;
    }

    private async Task WatchForExitAsync()
    {
        var message = await _connection.Closed.ConfigureAwait(false);
        FailActiveTurn(message);
    }

    private JsonArray McpServers()
    {
        if (_options.McpServer is not { } server) return [];

        if (!_supportsHttpMcp)
        {
            McpNotice = Localizer.Get(StringKeys.AgentSessionAcpNoHttpMcp, _options.AgentName);
            return [];
        }

        var header = new JsonObject { ["name"] = "Authorization", ["value"] = $"Bearer {server.Token}" };

        return
        [
            new JsonObject
            {
                ["type"] = "http",
                ["name"] = AgentInstructions.ServerName,
                ["url"] = server.Url,
                ["headers"] = new JsonArray(header)
            }
        ];
    }

    private async Task<JsonNode?> OpenSessionAsync(CancellationToken cancellation)
    {
        try
        {
            return await OpenSessionOnceAsync(cancellation).ConfigureAwait(false);
        }
        catch (AgentRpcException ex) when (NeedsSignIn(ex))
        {
            var automatic = _authMethods.FirstOrDefault(method => method.Id == _options.AutomaticAuthMethodId);
            if (automatic is not { IsDrivenByAgent: true }) throw new AgentSignInRequiredException(DescribeSignIn());

            await SignInAsync(automatic.Id, cancellation).ConfigureAwait(false);

            try
            {
                return await OpenSessionOnceAsync(cancellation).ConfigureAwait(false);
            }
            catch (AgentRpcException again) when (NeedsSignIn(again))
            {
                throw new AgentSignInRequiredException(DescribeSignIn());
            }
        }
    }

    /// <summary>Runs one of the agent's own sign-in methods; the agent opens its page or reads its key.</summary>
    public Task SignInAsync(string methodId, CancellationToken cancellation) =>
        _connection.RequestAsync("authenticate", new JsonObject { ["methodId"] = methodId }, cancellation);

    private static bool NeedsSignIn(AgentRpcException exception) =>
        exception.Code == AuthRequiredCode
        || exception.Message.Contains("authenticat", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("log in", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("login", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("sign in", StringComparison.OrdinalIgnoreCase);

    private string DescribeSignIn()
    {
        var instructions = string.Join(" ", _authMethods
            .Select(method => method.Description.Length > 0 ? $"{method.Name}: {method.Description}" : method.Name));

        if (instructions.Length == 0) instructions = Localizer.Get(StringKeys.AgentSessionAcpSignInFallback);

        return Localizer.Get(StringKeys.AgentSessionAcpSignIn, _options.AgentName, instructions);
    }

    private async Task<JsonNode?> OpenSessionOnceAsync(CancellationToken cancellation)
    {
        var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["mcpServers"] = McpServers() };

        if (_options.ResumeId is { } resumeId && (_supportsResume || _supportsLoad))
        {
            parameters["sessionId"] = resumeId;

            try
            {
                var method = _supportsResume ? "session/resume" : "session/load";
                var resumed = await _connection.RequestAsync(method, parameters, cancellation).ConfigureAwait(false);
                _sessionId = resumeId;

                return resumed;
            }
            catch (AgentRpcException ex) when (!NeedsSignIn(ex))
            {
                // A conversation the agent no longer has: start a new one; the session id tells the panel.
                parameters.Remove("sessionId");
            }
        }

        var created = await _connection.RequestAsync("session/new", parameters, cancellation).ConfigureAwait(false);
        _sessionId = created.Text("sessionId");

        return created;
    }

    private void ReadModels(JsonNode? response)
    {
        var option = response.Items("configOptions").FirstOrDefault(candidate => candidate.Text("category") == "model");

        if (option is not null)
        {
            _modelConfigId = option.Text("id");
            _models = SelectOptions(option);
            _currentModel = option.Text("currentValue");
            return;
        }

        var state = response.Object("models");
        if (state is null) return;

        _usesModelState = true;
        _currentModel = state.Text("currentModelId");
        _models = state.Items("availableModels")
            .Select(model => new AgentModel(model.Text("modelId") ?? "", model.Text("name") ?? model.Text("modelId") ?? ""))
            .Where(model => model.Id.Length > 0)
            .ToList();
    }

    private static List<AgentModel> SelectOptions(JsonNode option)
    {
        var models = new List<AgentModel>();

        foreach (var entry in option.Items("options"))
        {
            // A group holds its own options; a plain option has a value.
            var nested = entry.Items("options");
            IReadOnlyList<JsonNode> plain = nested.Count == 0 ? [entry] : nested;

            foreach (var model in plain)
            {
                if (model.Text("value") is { } value) models.Add(new AgentModel(value, model.Text("name") ?? value));
            }
        }

        return models;
    }

    public override async Task SelectModelAsync(string modelId, CancellationToken cancellation)
    {
        if (_models.Count > 0 && _models.All(model => model.Id != modelId))
            throw new ArgumentException(Localizer.Get(StringKeys.AgentSessionModelUnknown, modelId), nameof(modelId));

        if (_modelConfigId is { } configId)
        {
            var parameters = new JsonObject { ["sessionId"] = _sessionId, ["configId"] = configId, ["value"] = modelId };
            await _connection.RequestAsync("session/set_config_option", parameters, cancellation).ConfigureAwait(false);
        }
        else if (_usesModelState)
        {
            var parameters = new JsonObject { ["sessionId"] = _sessionId, ["modelId"] = modelId };
            await _connection.RequestAsync("session/set_model", parameters, cancellation).ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException(Localizer.Get(StringKeys.AgentSessionModelNotSelectable));
        }

        _currentModel = modelId;
    }

    protected override async Task RunTurnAsync(AgentPrompt prompt, AgentTurn turn)
    {
        lock (_gate)
        {
            _tools.Clear();
            _turn = turn;
        }

        if (McpNotice is { } notice && !_noticeShown)
        {
            _noticeShown = true;
            turn.Emit(new AgentActivity("basalt-unavailable", AgentActivityKind.Tool, notice, AgentActivityStatus.Failed));
        }

        var content = new JsonObject { ["type"] = "text", ["text"] = prompt.Combined() };
        var parameters = new JsonObject { ["sessionId"] = _sessionId, ["prompt"] = new JsonArray(content) };

        try
        {
            var response = await _connection.RequestAsync("session/prompt", parameters, CancellationToken.None).ConfigureAwait(false);
            EndFrom(turn, response.Text("stopReason"));
        }
        catch (AgentRpcException ex)
        {
            turn.End(turn.IsCancelling ? AgentTurnEnd.Cancelled : AgentTurnEnd.Failed, ex.Message);
        }
    }

    private static void EndFrom(AgentTurn turn, string? stopReason)
    {
        switch (stopReason)
        {
            case "cancelled":
                turn.End(AgentTurnEnd.Cancelled);
                break;

            case "max_tokens":
                turn.End(AgentTurnEnd.Failed, Localizer.Get(StringKeys.AgentSessionStopMaxTokens));
                break;

            case "max_turn_requests":
                turn.End(AgentTurnEnd.Failed, Localizer.Get(StringKeys.AgentSessionStopMaxTurnRequests));
                break;

            case "refusal":
                turn.End(AgentTurnEnd.Failed, Localizer.Get(StringKeys.AgentSessionStopRefusal));
                break;

            default:
                turn.End(turn.IsCancelling ? AgentTurnEnd.Cancelled : AgentTurnEnd.Completed);
                break;
        }
    }

    protected override Task InterruptAsync(AgentTurn turn) =>
        _connection.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = _sessionId }, CancellationToken.None);

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method != "session/update" || parameters.Text("sessionId") != _sessionId) return;

        var update = parameters.Get("update");
        var kind = update.Text("sessionUpdate");

        if (kind == "config_option_update")
        {
            ReadModels(update);
            return;
        }

        // Replayed history and updates between turns have no turn to go to.
        var turn = _turn;
        if (turn is null || turn.IsEnded) return;

        switch (kind)
        {
            case "agent_message_chunk":
                if (update.Get("content").Text("type") == "text") turn.Emit(new AgentTextDelta(update.Get("content").Text("text") ?? ""));
                break;

            case "agent_thought_chunk":
                if (update.Get("content").Text("type") == "text") turn.Emit(new AgentThoughtDelta(update.Get("content").Text("text") ?? ""));
                break;

            case "tool_call":
            case "tool_call_update":
                OnToolCall(turn, update);
                break;

            case "plan":
                turn.Emit(new AgentPlan(update.Items("entries").Select(PlanStepOf).ToList()));
                break;
        }
    }

    private static AgentPlanStep PlanStepOf(JsonNode entry) => new(
        entry.Text("content") ?? "",
        entry.Text("status") switch
        {
            "completed" => AgentPlanStepStatus.Completed,
            "in_progress" => AgentPlanStepStatus.InProgress,
            _ => AgentPlanStepStatus.Pending
        });

    /// <summary>An update carries only what changed, so what is known so far is kept and sent whole.</summary>
    private void OnToolCall(AgentTurn turn, JsonNode? update)
    {
        var id = update.Text("toolCallId");
        if (id is null) return;

        AgentActivity activity;

        lock (_gate)
        {
            if (!_tools.TryGetValue(id, out var tool)) _tools[id] = tool = new ToolState();

            if (update.Text("title") is { } title) tool.Title = title;
            if (update.Text("kind") is { } kind) tool.Kind = KindOf(kind);
            if (update.Text("status") is { } status) tool.Status = StatusOf(status);

            if (update.Get("content") is JsonArray) tool.Detail = DetailOf(update);
            else if (tool.Detail.Length == 0) tool.Detail = RawInputText(update);

            activity = new AgentActivity(id, tool.Kind, tool.Title, tool.Status, tool.Detail);
        }

        turn.Emit(activity);
    }

    private static AgentActivityKind KindOf(string kind) => kind switch
    {
        "read" => AgentActivityKind.Read,
        "edit" or "delete" or "move" => AgentActivityKind.Edit,
        "search" => AgentActivityKind.Search,
        "execute" => AgentActivityKind.Execute,
        "fetch" => AgentActivityKind.Fetch,
        _ => AgentActivityKind.Tool
    };

    private static AgentActivityStatus StatusOf(string status) => status switch
    {
        "completed" => AgentActivityStatus.Succeeded,
        "failed" => AgentActivityStatus.Failed,
        _ => AgentActivityStatus.Running
    };

    private static string DetailOf(JsonNode? update)
    {
        var builder = new StringBuilder();

        foreach (var item in update.Items("content"))
        {
            switch (item.Text("type"))
            {
                case "content":
                    builder.AppendLine(item.Get("content").Text("text"));
                    break;

                case "diff":
                    builder.AppendLine(item.Text("path"));
                    builder.AppendLine("--- before").AppendLine(item.Text("oldText"));
                    builder.AppendLine("+++ after").AppendLine(item.Text("newText"));
                    break;
            }
        }

        return AgentJson.Cap(builder.ToString().TrimEnd());
    }

    private static string RawInputText(JsonNode? update)
    {
        var input = update.Get("rawInput");
        if (input is null) return "";

        return input.Text("command") ?? input.Text("path") ?? AgentJson.Cap(input.ToJsonString());
    }

    private async Task<JsonNode?> HandleRequestAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        switch (method)
        {
            case "session/request_permission":
                return await AskPermissionAsync(parameters, cancellation).ConfigureAwait(false);

            case "fs/read_text_file":
                return await ReadFileAsync(parameters, cancellation).ConfigureAwait(false);

            default:
                throw new AgentRpcException(-32601, $"Method not found: {method}");
        }
    }

    private async Task<JsonNode?> ReadFileAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        if (_options.ReadTextFile is not { } reader || parameters.Text("sessionId") != _sessionId)
            throw new AgentRpcException(-32601, "Method not found: fs/read_text_file");

        var path = parameters.Text("path") ?? throw new AgentRpcException(-32602, "path is required");
        var line = (int?)parameters.Number("line");
        var limit = (int?)parameters.Number("limit");

        try
        {
            return new JsonObject { ["content"] = await reader(path, line, limit, cancellation).ConfigureAwait(false) };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AgentRpcException(-32002, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            throw new AgentRpcException(-32603, ex.Message);
        }
    }

    private async Task<JsonNode?> AskPermissionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var turn = _turn;
        var options = parameters.Items("options");

        if (turn is null || turn.IsEnded) return Cancelled();

        var toolCall = parameters.Get("toolCall");
        var id = toolCall.Text("toolCallId") ?? "";
        var known = KnownTool(id);

        var kind = toolCall.Text("kind") is { } kindText ? KindOf(kindText) : known.Kind;
        var title = toolCall.Text("title") ?? known.Title;
        var detail = toolCall.Get("content") is JsonArray ? DetailOf(toolCall) : RawInputText(toolCall);
        if (detail.Length == 0) detail = known.Detail;

        var choices = new List<AgentPermission>();
        if (FindOption(options, "allow_once") is not null) choices.Add(AgentPermission.AllowOnce);
        if (FindOption(options, "allow_always") is not null) choices.Add(AgentPermission.AllowForSession);
        if (FindOption(options, "reject_once", "reject_always") is not null || choices.Count == 0) choices.Add(AgentPermission.Reject);

        var request = turn.Ask(new AgentPermissionRequest(id, kind, title, detail, choices));
        var answer = await request.Answer.WaitAsync(cancellation).ConfigureAwait(false);

        if (answer == AgentPermission.Reject && turn.IsCancelling) return Cancelled();

        var chosen = answer switch
        {
            AgentPermission.AllowOnce => FindOption(options, "allow_once", "allow_always"),
            AgentPermission.AllowForSession => FindOption(options, "allow_always", "allow_once"),
            _ => FindOption(options, "reject_once", "reject_always")
        };

        if (chosen is null) return Cancelled();

        var outcome = new JsonObject { ["outcome"] = "selected", ["optionId"] = chosen.Text("optionId") };

        return new JsonObject { ["outcome"] = outcome };
    }

    private ToolState KnownTool(string id)
    {
        lock (_gate) return _tools.TryGetValue(id, out var tool) ? tool : new ToolState();
    }

    private static JsonNode? FindOption(IReadOnlyList<JsonNode> options, params string[] kinds)
    {
        foreach (var kind in kinds)
        {
            var match = options.FirstOrDefault(option => option.Text("kind") == kind);
            if (match is not null) return match;
        }

        return null;
    }

    private static JsonObject Cancelled() => new() { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };

    protected override async ValueTask DisposeCoreAsync() => await _connection.DisposeAsync().ConfigureAwait(false);

    private sealed class ToolState
    {
        public string Title { get; set; } = "";

        public AgentActivityKind Kind { get; set; } = AgentActivityKind.Tool;

        public AgentActivityStatus Status { get; set; } = AgentActivityStatus.Running;

        public string Detail { get; set; } = "";
    }
}
