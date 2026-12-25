using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <param name="ApiKey">The user's Anthropic API key. It is the only way in: a stored subscription is never used.</param>
/// <param name="ConfigDirectory">A folder the IDE owns, so nothing stored by the user's own Claude Code is found.</param>
/// <param name="BaseUrl">Where the API is; null for Anthropic's own. Tests point it at a local server.</param>
internal sealed record ClaudeSessionOptions(
    string WorkingDirectory,
    string ApiKey,
    string ConfigDirectory,
    AgentMcpEndpoint? McpServer = null,
    IReadOnlyList<string>? SelfApprovingTools = null,
    string? Model = null,
    string? ResumeId = null,
    string? BaseUrl = null,
    TimeSpan? InterruptTimeout = null,
    TimeSpan? StartTimeout = null);

/// <summary>
/// How the unmodified `claude` program is started for the panel, which must
/// never fall back to a subscription login the user keeps for the terminal.
///
/// Three things hold that back, and each was measured against the real
/// program: `--bare` (it reads only ANTHROPIC_API_KEY and never the keychain),
/// a configuration folder of the IDE's own, and an environment made of a short
/// list of names. The last matters: `--bare` alone still sent
/// ANTHROPIC_AUTH_TOKEN as a bearer token.
/// </summary>
internal static class ClaudeLaunch
{
    private static readonly HashSet<string> InheritedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT",
        "TEMP", "TMP", "TMPDIR", "LANG", "LANGUAGE", "LC_ALL", "TERM", "SHELL", "USER", "LOGNAME", "USERNAME",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS"
    };

    public static AgentLaunch Create(
        string program,
        ClaudeSessionOptions options,
        string sessionId,
        bool resume,
        string? model,
        IReadOnlyDictionary<string, string> inheritedEnvironment) =>
        new(program, Arguments(options, sessionId, resume, model), options.WorkingDirectory,
            Environment(options, inheritedEnvironment), ReplaceEnvironment: true);

    public static IReadOnlyList<string> Arguments(ClaudeSessionOptions options, string sessionId, bool resume, string? model)
    {
        List<string> arguments =
        [
            "--bare", "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--permission-prompt-tool", "stdio",
            "--strict-mcp-config"
        ];

        if (options.McpServer is { } server)
        {
            var allowed = (options.SelfApprovingTools ?? []).Select(tool => $"mcp__{AgentInstructions.ServerName}__{tool}");

            arguments.AddRange(["--mcp-config", AgentInstructions.McpConfigurationJson(server.Url, withToolFilter: false)]);
            arguments.AddRange(["--allowedTools", string.Join(',', allowed)]);
        }

        // Its own editing tools would write past the review.
        arguments.AddRange(["--disallowedTools", "Edit,Write,NotebookEdit"]);
        arguments.AddRange(["--append-system-prompt", AgentInstructions.Guidance]);

        if (model is not null) arguments.AddRange(["--model", model]);

        arguments.AddRange([resume ? "--resume" : "--session-id", sessionId]);

        return arguments;
    }

    public static IReadOnlyDictionary<string, string> Environment(
        ClaudeSessionOptions options, IReadOnlyDictionary<string, string> inherited)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in inherited)
        {
            if (InheritedNames.Contains(name) || name.StartsWith("LC_", StringComparison.OrdinalIgnoreCase)) environment[name] = value;
        }

        environment["ANTHROPIC_API_KEY"] = options.ApiKey;
        environment["CLAUDE_CONFIG_DIR"] = options.ConfigDirectory;
        environment["ANTHROPIC_CONFIG_DIR"] = options.ConfigDirectory;
        environment["MCP_TOOL_TIMEOUT"] = $"{AgentInstructions.ToolTimeoutSeconds * 1000L}";

        if (options.McpServer is { } server) environment[AgentInstructions.TokenVariable] = server.Token;
        if (options.BaseUrl is { } baseUrl) environment["ANTHROPIC_BASE_URL"] = baseUrl;

        return environment;
    }
}

/// <summary>
/// Claude through the `claude` program in stream-json mode with the user's API
/// key: one process for the conversation, a line of JSON for each message.
///
/// Permissions arrive as control requests on the same stream (verified:
/// `--permission-prompt-tool stdio`), a turn is interrupted by a control
/// request, and a program that died or would not stop is started again with
/// `--resume` on the next prompt.
/// </summary>
internal sealed class ClaudeAgentSession : AgentSessionBase
{
    private static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(30);

    private readonly string _program;
    private readonly Func<AgentLaunch, IAgentTransport> _startTransport;
    private readonly ClaudeSessionOptions _options;
    private readonly IReadOnlyDictionary<string, string> _inheritedEnvironment;
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _controls = [];
    private readonly Dictionary<string, AgentPermissionRequest> _openPermissions = [];
    private readonly Dictionary<string, ToolState> _tools = [];
    private readonly HashSet<string> _streamedMessages = [];
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _gate = new();
    private readonly string _sessionId;
    private JsonLineConnection? _connection;
    private JsonLineConnection? _readyConnection;
    private IReadOnlyList<AgentModel> _models = [];
    private string? _selectedModel;
    private bool _hasConversation;
    private bool _isInterrupting;
    private long _nextControl;
    private AgentTurn? _turn;

    public ClaudeAgentSession(
        string program,
        Func<AgentLaunch, IAgentTransport> startTransport,
        ClaudeSessionOptions options,
        IReadOnlyDictionary<string, string>? inheritedEnvironment = null)
        : base(options.InterruptTimeout)
    {
        _program = program;
        _startTransport = startTransport;
        _options = options;
        _inheritedEnvironment = inheritedEnvironment ?? CurrentEnvironment();
        _selectedModel = options.Model;
        _hasConversation = options.ResumeId is not null;
        _sessionId = options.ResumeId ?? Guid.NewGuid().ToString();
    }

    private static Dictionary<string, string> CurrentEnvironment() =>
        System.Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)(entry.Value ?? ""));

    protected override async Task<AgentSessionInfo> StartCoreAsync(CancellationToken cancellation)
    {
        // Before any process: without a key there is nothing to start.
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new AgentSignInRequiredException(Localizer.Get(StringKeys.AgentSessionClaudeNeedsKey));

        await EnsureConnectionAsync(cancellation).ConfigureAwait(false);

        return new AgentSessionInfo(_sessionId, _models, _selectedModel ?? _models.FirstOrDefault()?.Id);
    }

    private async Task<JsonLineConnection> EnsureConnectionAsync(CancellationToken cancellation)
    {
        await _connectGate.WaitAsync(cancellation).ConfigureAwait(false);

        try
        {
            if (_connection is { IsClosed: false } live) return live;

            if (_connection is not null) await _connection.DisposeAsync().ConfigureAwait(false);

            try
            {
                return await LaunchAsync(_hasConversation, cancellation).ConfigureAwait(false);
            }
            catch (AgentConnectionClosedException) when (_hasConversation && !cancellation.IsCancellationRequested)
            {
                // The program exits at once when it is told to resume a conversation it never wrote down, as
                // after a first question refused for its key. The same id then starts the conversation.
                if (_connection is not null) await _connection.DisposeAsync().ConfigureAwait(false);

                return await LaunchAsync(resume: false, cancellation).ConfigureAwait(false);
            }
        }
        catch
        {
            if (_connection is { } failed)
            {
                _connection = null;
                await failed.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task<JsonLineConnection> LaunchAsync(bool resume, CancellationToken cancellation)
    {
        var launch = ClaudeLaunch.Create(_program, _options, _sessionId, resume, _selectedModel, _inheritedEnvironment);
        var connection = new JsonLineConnection(_startTransport(launch), JsonLineDialect.Raw)
        {
            OtherMessageHandler = OnLine,
            Secrets = [_options.ApiKey, _options.McpServer?.Token ?? ""]
        };

        connection.Start();
        _connection = connection;
        _ = WatchForExitAsync(connection);

        await InitializeAsync(connection, cancellation).ConfigureAwait(false);
        _readyConnection = connection;

        return connection;
    }

    private async Task WatchForExitAsync(JsonLineConnection connection)
    {
        var message = await connection.Closed.ConfigureAwait(false);

        // One that ends while it starts fails its launch, which may be tried again within the same turn.
        if (ReferenceEquals(connection, _connection) && ReferenceEquals(connection, _readyConnection)) FailActiveTurn(message);

        lock (_gate)
        {
            foreach (var waiter in _controls.Values) waiter.TrySetException(new AgentConnectionClosedException(message));
            _controls.Clear();
        }
    }

    /// <summary>Asks the program who it is signed in as, and refuses to go on unless it is the API key.</summary>
    private async Task InitializeAsync(JsonLineConnection connection, CancellationToken cancellation)
    {
        var timeout = _options.StartTimeout ?? DefaultStartTimeout;
        JsonNode? response;

        try
        {
            response = await SendControlAsync(connection, "initialize", null, cancellation).WaitAsync(timeout, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(Localizer.Get(StringKeys.AgentSessionStartTimeout, (int)timeout.TotalSeconds));
        }

        var account = response.Object("account");
        var usesApiKey = account.Text("apiKeySource") == "ANTHROPIC_API_KEY";
        var usesToken = account.Text("tokenSource") is { } source && source != "none";

        if (!usesApiKey || usesToken)
        {
            var found = $"{account.Text("apiKeySource")}/{account.Text("tokenSource")}";
            throw new InvalidOperationException(Localizer.Get(StringKeys.AgentSessionClaudeWrongAccount, found));
        }

        _models = response.Items("models")
            .Select(model => new AgentModel(model.Text("value") ?? "", model.Text("displayName") ?? model.Text("value") ?? ""))
            .Where(model => model.Id.Length > 0)
            .ToList();
    }

    private async Task<JsonNode?> SendControlAsync(
        JsonLineConnection connection, string subtype, JsonObject? extra, CancellationToken cancellation)
    {
        var id = $"basalt-{Interlocked.Increment(ref _nextControl)}";
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate) _controls[id] = waiter;

        var request = new JsonObject { ["subtype"] = subtype };

        if (extra is not null)
        {
            foreach (var (name, value) in extra.ToList())
            {
                extra.Remove(name);
                request[name] = value;
            }
        }

        var message = new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request };

        try
        {
            await connection.WriteAsync(message, cancellation).ConfigureAwait(false);
            return await waiter.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _controls.Remove(id);
        }
    }

    public override async Task SelectModelAsync(string modelId, CancellationToken cancellation)
    {
        if (_models.Count > 0 && _models.All(model => model.Id != modelId))
            throw new ArgumentException(Localizer.Get(StringKeys.AgentSessionModelUnknown, modelId), nameof(modelId));

        _selectedModel = modelId == "default" ? null : modelId;

        if (_connection is not { IsClosed: false } live) return;

        var extra = new JsonObject();
        if (_selectedModel is not null) extra["model"] = _selectedModel;

        await SendControlAsync(live, "set_model", extra, cancellation).ConfigureAwait(false);
    }

    protected override async Task RunTurnAsync(AgentPrompt prompt, AgentTurn turn)
    {
        // A program that died or was stopped is started again, continuing the same conversation.
        var connection = await EnsureConnectionAsync(CancellationToken.None).ConfigureAwait(false);

        lock (_gate)
        {
            _tools.Clear();
            _streamedMessages.Clear();
            _isInterrupting = false;
            _turn = turn;
        }

        var content = new JsonObject { ["type"] = "text", ["text"] = prompt.Combined() };
        var message = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(content) }
        };

        _hasConversation = true;
        await connection.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
    }

    protected override async Task InterruptAsync(AgentTurn turn)
    {
        _isInterrupting = true;

        if (_connection is { IsClosed: false } live)
            await SendControlAsync(live, "interrupt", null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The program did not stop: drop it, and the next prompt starts one that resumes the conversation.</summary>
    protected override async Task OnInterruptTimedOutAsync()
    {
        var stuck = _connection;
        _connection = null;

        if (stuck is not null) await stuck.DisposeAsync().ConfigureAwait(false);
    }

    private void OnLine(JsonObject line)
    {
        switch (line.Text("type"))
        {
            case "stream_event":
                OnStreamEvent(line);
                break;

            case "assistant":
                OnAssistant(line);
                break;

            case "user":
                OnToolResults(line);
                break;

            case "result":
                OnResult(line);
                break;

            case "system":
                OnSystem(line);
                break;

            case "control_request":
                _ = AnswerControlRequestAsync(line);
                break;

            case "control_response":
                OnControlResponse(line);
                break;

            case "control_cancel_request":
                CancelPermission(line.Text("request_id"));
                break;
        }
    }

    private void OnControlResponse(JsonObject line)
    {
        var response = line.Object("response");
        TaskCompletionSource<JsonNode?>? waiter;

        lock (_gate)
        {
            if (!_controls.TryGetValue(response.Text("request_id") ?? "", out waiter)) return;
        }

        if (response.Text("subtype") == "error")
        {
            waiter.TrySetException(new InvalidOperationException(response.Text("error") ?? ""));
            return;
        }

        waiter.TrySetResult(response.Get("response").Copy());
    }

    private void OnStreamEvent(JsonObject line)
    {
        var turn = _turn;
        if (turn is null || turn.IsEnded || line.Get("parent_tool_use_id") is not null) return;

        var streamEvent = line.Get("event");

        switch (streamEvent.Text("type"))
        {
            case "content_block_start":
                var block = streamEvent.Get("content_block");

                if (block.Text("type") == "tool_use") StartTool(turn, block);
                break;

            case "content_block_delta":
                var delta = streamEvent.Get("delta");

                if (line.Text("api_message_id") is { } messageId) lock (_gate) _streamedMessages.Add(messageId);

                if (delta.Text("type") == "text_delta") turn.Emit(new AgentTextDelta(delta.Text("text") ?? ""));
                if (delta.Text("type") == "thinking_delta") turn.Emit(new AgentThoughtDelta(delta.Text("thinking") ?? ""));
                break;
        }
    }

    private void StartTool(AgentTurn turn, JsonNode? block)
    {
        var id = block.Text("id");
        if (id is null) return;

        var name = block.Text("name") ?? "";
        var tool = new ToolState(KindOf(name), name);

        lock (_gate) _tools[id] = tool;

        turn.Emit(new AgentActivity(id, tool.Kind, tool.Title, AgentActivityStatus.Running));
    }

    /// <summary>The finished message: it has the whole input of each tool, which the stream gave in pieces.</summary>
    private void OnAssistant(JsonObject line)
    {
        var turn = _turn;
        if (turn is null || turn.IsEnded || line.Get("parent_tool_use_id") is not null) return;

        var message = line.Get("message");
        var messageId = message.Text("id");
        bool wasStreamed;

        lock (_gate) wasStreamed = messageId is not null && _streamedMessages.Contains(messageId);

        foreach (var block in message.Items("content"))
        {
            switch (block.Text("type"))
            {
                case "text" when !wasStreamed:
                    turn.Emit(new AgentTextDelta(block.Text("text") ?? ""));
                    break;

                case "tool_use":
                    DescribeTool(turn, block);
                    break;
            }
        }
    }

    private void DescribeTool(AgentTurn turn, JsonNode block)
    {
        var id = block.Text("id");
        var name = block.Text("name") ?? "";
        var input = block.Get("input");
        if (id is null) return;

        if (name == "TodoWrite")
        {
            turn.Emit(new AgentPlan(input.Items("todos").Select(PlanStepOf).ToList()));
            return;
        }

        var tool = new ToolState(KindOf(name), TitleOf(name, input));

        lock (_gate) _tools[id] = tool;

        turn.Emit(new AgentActivity(id, tool.Kind, tool.Title, AgentActivityStatus.Running, DetailOf(name, input)));
    }

    private static AgentPlanStep PlanStepOf(JsonNode todo) => new(
        todo.Text("content") ?? "",
        todo.Text("status") switch
        {
            "completed" => AgentPlanStepStatus.Completed,
            "in_progress" => AgentPlanStepStatus.InProgress,
            _ => AgentPlanStepStatus.Pending
        });

    private void OnToolResults(JsonObject line)
    {
        var turn = _turn;
        if (turn is null || turn.IsEnded) return;

        foreach (var block in line.Get("message").Items("content"))
        {
            if (block.Text("type") != "tool_result" || block.Text("tool_use_id") is not { } id) continue;

            ToolState tool;
            lock (_gate) tool = _tools.TryGetValue(id, out var known) ? known : new ToolState(AgentActivityKind.Tool, "");

            var status = block.Flag("is_error") ? AgentActivityStatus.Failed : AgentActivityStatus.Succeeded;
            turn.Emit(new AgentActivity(id, tool.Kind, tool.Title, status, ResultText(block.Get("content"))));
        }
    }

    private static string ResultText(JsonNode? content)
    {
        if (content is JsonValue value && value.TryGetValue<string>(out var text)) return AgentJson.Cap(text);

        var parts = content is JsonArray array ? array.Select(part => part.Text("text")).OfType<string>() : [];

        return AgentJson.Cap(string.Join("\n", parts));
    }

    private void OnSystem(JsonObject line)
    {
        if (line.Text("subtype") != "api_retry") return;

        // A refused key is retried up to ten times with growing waits; the user should not sit through that.
        var status = line.Number("error_status");
        var turn = _turn;

        if (status is 401 or 403 && turn is { IsEnded: false })
        {
            turn.End(AgentTurnEnd.Failed, Localizer.Get(StringKeys.AgentSessionClaudeKeyRefused));
            _ = DropConnectionAsync();
        }
    }

    private async Task DropConnectionAsync()
    {
        var stuck = _connection;
        _connection = null;

        if (stuck is not null) await stuck.DisposeAsync().ConfigureAwait(false);
    }

    private void OnResult(JsonObject line)
    {
        var turn = _turn;
        if (turn is null || turn.IsEnded) return;

        var reason = line.Text("terminal_reason") ?? "";

        if (_isInterrupting || reason.StartsWith("aborted", StringComparison.Ordinal))
        {
            turn.End(AgentTurnEnd.Cancelled);
            return;
        }

        if (!line.Flag("is_error") && line.Text("subtype") == "success")
        {
            turn.End(AgentTurnEnd.Completed);
            return;
        }

        var text = line.Text("result") ?? string.Join(" ", line.Items("errors").Select(error => error.ToString()));
        var isRefused = text.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase)
            || text.Contains("authentication", StringComparison.OrdinalIgnoreCase);

        // Claude Code's own text tells the user to run /login, which would lead to a subscription.
        turn.End(AgentTurnEnd.Failed, isRefused ? Localizer.Get(StringKeys.AgentSessionClaudeKeyRefused) : text);
    }

    private async Task AnswerControlRequestAsync(JsonObject line)
    {
        var id = line.Text("request_id") ?? "";
        var request = line.Object("request");
        var connection = _connection;
        if (connection is null) return;

        JsonObject response;

        if (request.Text("subtype") == "can_use_tool")
        {
            var decision = await DecideAsync(id, request).ConfigureAwait(false);
            response = new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = decision };
        }
        else
        {
            // Hooks and the like: not offered, and answered so the program never waits.
            response = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "Not supported by Basalt." };
        }

        try
        {
            await connection.WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = response }, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (AgentConnectionClosedException)
        {
            // The program left before it heard the answer.
        }
    }

    private async Task<JsonObject> DecideAsync(string requestId, JsonNode? request)
    {
        var turn = _turn;
        var name = request.Text("tool_name") ?? "";
        var input = request.Get("input");

        if (turn is null || turn.IsEnded) return Deny("");

        var title = request.Text("description") is { Length: > 0 } description && name != "Bash" ? description : TitleOf(name, input);
        AgentPermission[] choices = [AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject];
        var ask = new AgentPermissionRequest(requestId, KindOf(name), title, DetailOf(name, input), choices);

        lock (_gate) _openPermissions[requestId] = ask;

        turn.Ask(ask);
        var answer = await ask.Answer.ConfigureAwait(false);

        lock (_gate) _openPermissions.Remove(requestId);

        return answer switch
        {
            AgentPermission.AllowOnce => Allow(input, forSession: false, name),
            AgentPermission.AllowForSession => Allow(input, forSession: true, name),
            _ => Deny(turn.IsCancelling ? "cancelled" : "")
        };
    }

    private void CancelPermission(string? requestId)
    {
        AgentPermissionRequest? open;

        lock (_gate) _openPermissions.TryGetValue(requestId ?? "", out open);

        open?.TryAnswer(AgentPermission.Reject);
    }

    private static JsonObject Allow(JsonNode? input, bool forSession, string toolName)
    {
        var decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input.Copy() ?? new JsonObject() };

        if (!forSession) return decision;

        var rule = new JsonObject
        {
            ["type"] = "addRules",
            ["rules"] = new JsonArray(new JsonObject { ["toolName"] = toolName }),
            ["behavior"] = "allow",
            ["destination"] = "session"
        };

        decision["updatedPermissions"] = new JsonArray(rule);

        return decision;
    }

    private static JsonObject Deny(string message) => new()
    {
        ["behavior"] = "deny",
        ["message"] = message.Length > 0 ? message : "The user declined.",
        ["interrupt"] = false
    };

    private static AgentActivityKind KindOf(string tool) => tool switch
    {
        "Read" or "NotebookRead" or "LS" => AgentActivityKind.Read,
        "Grep" or "Glob" => AgentActivityKind.Search,
        "Bash" or "PowerShell" => AgentActivityKind.Execute,
        "WebFetch" or "WebSearch" => AgentActivityKind.Fetch,
        "Edit" or "Write" or "NotebookEdit" or "MultiEdit" => AgentActivityKind.Edit,
        _ => AgentActivityKind.Tool
    };

    private static string TitleOf(string tool, JsonNode? input)
    {
        var detail = input.Text("command") ?? input.Text("file_path") ?? input.Text("path")
            ?? input.Text("pattern") ?? input.Text("url") ?? input.Text("query");

        if (tool.StartsWith("mcp__", StringComparison.Ordinal)) tool = tool["mcp__".Length..].Replace("__", "/", StringComparison.Ordinal);

        return detail is null ? tool : tool is "Bash" or "PowerShell" ? detail : $"{tool}: {detail}";
    }

    private static string DetailOf(string tool, JsonNode? input)
    {
        if (input is null) return "";

        return input.Text("command") ?? AgentJson.Cap(input.ToJsonString());
    }

    protected override async ValueTask DisposeCoreAsync()
    {
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record ToolState(AgentActivityKind Kind, string Title);
}
