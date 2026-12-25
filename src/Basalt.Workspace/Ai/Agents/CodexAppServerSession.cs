using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <param name="Sandbox">What the agent's own tools may touch; changes go through the IDE's tools, so it reads only.</param>
internal sealed record CodexSessionOptions(
    string WorkingDirectory,
    string? Model = null,
    string? ResumeId = null,
    string DeveloperInstructions = AgentInstructions.Guidance,
    string Sandbox = "read-only",
    string ApprovalPolicy = "on-request",
    string ClientVersion = "1.0",
    TimeSpan? InterruptTimeout = null);

/// <summary>
/// ChatGPT (Codex) through `codex app-server`: JSON-RPC over standard input and
/// output, the same protocol its VS Code extension uses.
///
/// The shapes come from the schema the program itself generates
/// (<c>codex app-server generate-json-schema</c>). Sign-in, token storage and
/// the model are the program's; the IDE only opens the page it names.
/// </summary>
internal sealed class CodexAppServerSession : AgentSessionBase, IAgentSignInProvider
{
    private readonly JsonLineConnection _connection;
    private readonly CodexSessionOptions _options;
    private readonly Dictionary<string, JsonObject> _logins = [];
    private readonly Dictionary<string, TaskCompletionSource<string?>> _loginResults = [];
    private readonly Dictionary<string, ItemState> _items = [];
    private readonly object _gate = new();
    private bool _initialized;
    private string? _threadId;
    private string? _selectedModel;
    private IReadOnlyList<AgentModel> _models = [];
    private TurnState? _turnState;

    public CodexAppServerSession(IAgentTransport transport, CodexSessionOptions options)
        : base(options.InterruptTimeout)
    {
        _options = options;
        _selectedModel = options.Model;
        _connection = new JsonLineConnection(transport, JsonLineDialect.JsonRpcWithoutVersion)
        {
            RequestHandler = HandleRequestAsync,
            NotificationHandler = OnNotification
        };
    }

    protected override async Task<AgentSessionInfo> StartCoreAsync(CancellationToken cancellation)
    {
        await EnsureInitializedAsync(cancellation).ConfigureAwait(false);

        var account = await _connection.RequestAsync("account/read", new JsonObject { ["refreshToken"] = false }, cancellation)
            .ConfigureAwait(false);

        if (account.Flag("requiresOpenaiAuth") && account.Get("account") is null)
            throw new AgentSignInRequiredException(Localizer.Get(StringKeys.AgentSessionCodexSignIn));

        var thread = await OpenThreadAsync(cancellation).ConfigureAwait(false);
        _threadId = thread.Get("thread").Text("id");

        _models = await ListModelsAsync(cancellation).ConfigureAwait(false);

        return new AgentSessionInfo(_threadId, _models, _selectedModel ?? thread.Text("model"));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellation)
    {
        if (_initialized) return;

        _connection.Start();
        _ = WatchForExitAsync();

        var clientInfo = new JsonObject
        {
            ["name"] = "basalt_ide",
            ["title"] = "Basalt",
            ["version"] = _options.ClientVersion
        };

        await _connection.RequestAsync("initialize", new JsonObject { ["clientInfo"] = clientInfo }, cancellation)
            .ConfigureAwait(false);
        await _connection.NotifyAsync("initialized", null, cancellation).ConfigureAwait(false);

        _initialized = true;
    }

    private async Task WatchForExitAsync()
    {
        var message = await _connection.Closed.ConfigureAwait(false);

        FailActiveTurn(message);

        lock (_gate)
        {
            foreach (var result in _loginResults.Values) result.TrySetResult(message);
        }
    }

    private async Task<JsonNode?> OpenThreadAsync(CancellationToken cancellation)
    {
        var parameters = new JsonObject
        {
            ["cwd"] = _options.WorkingDirectory,
            ["sandbox"] = _options.Sandbox,
            ["approvalPolicy"] = _options.ApprovalPolicy,
            ["developerInstructions"] = _options.DeveloperInstructions
        };

        if (_selectedModel is not null) parameters["model"] = _selectedModel;

        if (_options.ResumeId is { } resumeId)
        {
            var resume = (JsonObject)parameters.DeepClone();
            resume["threadId"] = resumeId;
            resume["excludeTurns"] = true;

            try
            {
                return await _connection.RequestAsync("thread/resume", resume, cancellation).ConfigureAwait(false);
            }
            catch (AgentRpcException)
            {
                // A conversation the program no longer has: start a new one; the session id tells the panel.
            }
        }

        parameters["serviceName"] = "basalt_ide";

        return await _connection.RequestAsync("thread/start", parameters, cancellation).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AgentModel>> ListModelsAsync(CancellationToken cancellation)
    {
        var models = new List<AgentModel>();
        string? cursor = null;

        try
        {
            for (var page = 0; page < 10; page++)
            {
                var parameters = new JsonObject { ["limit"] = 100, ["includeHidden"] = false };
                if (cursor is not null) parameters["cursor"] = cursor;

                var response = await _connection.RequestAsync("model/list", parameters, cancellation).ConfigureAwait(false);

                foreach (var model in response.Items("data"))
                {
                    if (model.Flag("hidden")) continue;

                    var id = model.Text("model") ?? model.Text("id");
                    if (id is not null) models.Add(new AgentModel(id, model.Text("displayName") ?? id));
                }

                cursor = response.Text("nextCursor");
                if (cursor is null) break;
            }
        }
        catch (AgentRpcException)
        {
            // Without a list the panel offers no choice; the program still picks its own model.
        }

        return models;
    }

    public override Task SelectModelAsync(string modelId, CancellationToken cancellation)
    {
        if (_models.Count > 0 && _models.All(model => model.Id != modelId))
            throw new ArgumentException(Localizer.Get(StringKeys.AgentSessionModelUnknown, modelId), nameof(modelId));

        _selectedModel = modelId;

        return Task.CompletedTask;
    }

    public async Task<AgentSignInFlow> BeginSignInAsync(CancellationToken cancellation)
    {
        await EnsureInitializedAsync(cancellation).ConfigureAwait(false);

        var response = await _connection.RequestAsync(
            "account/login/start", new JsonObject { ["type"] = "chatgpt" }, cancellation).ConfigureAwait(false);

        var loginId = response.Text("loginId") ?? "";
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate) _loginResults[loginId] = result;

        return new AgentSignInFlow(
            response.Text("authUrl") ?? "",
            result.Task,
            () => CancelSignInAsync(loginId, result));
    }

    private async Task CancelSignInAsync(string loginId, TaskCompletionSource<string?> result)
    {
        result.TrySetResult("cancelled");

        await _connection.RequestAsync(
            "account/login/cancel", new JsonObject { ["loginId"] = loginId }, CancellationToken.None).ConfigureAwait(false);
    }

    protected override async Task RunTurnAsync(AgentPrompt prompt, AgentTurn turn)
    {
        var state = new TurnState(turn);

        lock (_gate)
        {
            _items.Clear();
            _turnState = state;
        }

        var text = new JsonObject { ["type"] = "text", ["text"] = prompt.Combined(), ["text_elements"] = new JsonArray() };
        var parameters = new JsonObject { ["threadId"] = _threadId, ["input"] = new JsonArray(text) };
        if (_selectedModel is not null) parameters["model"] = _selectedModel;

        var response = await _connection.RequestAsync("turn/start", parameters, CancellationToken.None).ConfigureAwait(false);
        state.TurnId.TrySetResult(response.Get("turn").Text("id") ?? "");
    }

    protected override async Task InterruptAsync(AgentTurn turn)
    {
        var state = _turnState;
        if (state is null || !ReferenceEquals(state.Turn, turn)) return;

        var turnId = await state.TurnId.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var parameters = new JsonObject { ["threadId"] = _threadId, ["turnId"] = turnId };

        await _connection.RequestAsync("turn/interrupt", parameters, CancellationToken.None).ConfigureAwait(false);
    }

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method == "account/login/completed")
        {
            OnLoginCompleted(parameters);
            return;
        }

        var state = _turnState;
        if (state is null || state.Turn.IsEnded) return;
        if (parameters.Text("threadId") != _threadId) return;

        if (parameters.Text("turnId") is { } turnId) state.TurnId.TrySetResult(turnId);

        switch (method)
        {
            case "item/agentMessage/delta":
                MarkDelta(parameters);
                state.Turn.Emit(new AgentTextDelta(parameters.Text("delta") ?? ""));
                break;

            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
                MarkDelta(parameters);
                state.Turn.Emit(new AgentThoughtDelta(parameters.Text("delta") ?? ""));
                break;

            case "item/reasoning/summaryPartAdded":
                if ((parameters.Number("summaryIndex") ?? 0) > 0) state.Turn.Emit(new AgentThoughtDelta("\n\n"));
                break;

            case "item/started":
                OnItemStarted(state, parameters.Get("item"));
                break;

            case "item/completed":
                OnItemCompleted(state, parameters.Get("item"));
                break;

            case "item/commandExecution/outputDelta":
                OnOutputDelta(state, parameters);
                break;

            case "turn/plan/updated":
                state.Turn.Emit(new AgentPlan(parameters.Items("plan").Select(PlanStepOf).ToList()));
                break;

            case "error":
                if (!parameters.Flag("willRetry")) state.LastError = parameters.Get("error").Text("message");
                break;

            case "turn/completed":
                OnTurnCompleted(state, parameters.Get("turn"));
                break;
        }
    }

    private void MarkDelta(JsonNode? parameters)
    {
        if (parameters.Text("itemId") is not { } itemId) return;

        lock (_gate)
        {
            if (!_items.TryGetValue(itemId, out var item)) _items[itemId] = item = new ItemState();
            item.HadDeltas = true;
        }
    }

    private void OnItemStarted(TurnState state, JsonNode? item)
    {
        var id = item.Text("id");
        if (id is null) return;

        var describe = Describe(item);
        if (describe is null) return;

        ItemState entry;

        lock (_gate)
        {
            if (!_items.TryGetValue(id, out entry!)) _items[id] = entry = new ItemState();
            entry.Kind = describe.Kind;
            entry.Title = describe.Title;
        }

        state.Turn.Emit(new AgentActivity(id, describe.Kind, describe.Title, AgentActivityStatus.Running, describe.Detail));
    }

    private void OnItemCompleted(TurnState state, JsonNode? item)
    {
        var id = item.Text("id");
        var type = item.Text("type");
        if (id is null) return;

        ItemState entry;
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out entry!)) _items[id] = entry = new ItemState();
        }

        if (type == "agentMessage" && !entry.HadDeltas && item.Text("text") is { Length: > 0 } message)
        {
            state.Turn.Emit(new AgentTextDelta(message));
            return;
        }

        if (type == "reasoning" && !entry.HadDeltas)
        {
            var summary = string.Join("\n\n", item.Items("summary").Select(part => part.ToString()));
            if (summary.Length > 0) state.Turn.Emit(new AgentThoughtDelta(summary));
            return;
        }

        var describe = Describe(item);
        if (describe is null) return;

        var detail = entry.Output.Length > 0 && describe.Detail.Length == 0 ? entry.Output.ToString() : describe.Detail;
        state.Turn.Emit(new AgentActivity(id, describe.Kind, describe.Title, describe.Status, AgentJson.Cap(detail)));
    }

    private void OnOutputDelta(TurnState state, JsonNode? parameters)
    {
        if (parameters.Text("itemId") is not { } itemId) return;

        ItemState entry;

        lock (_gate)
        {
            if (!_items.TryGetValue(itemId, out entry!)) return;
            entry.Output.Append(parameters.Text("delta"));
        }

        state.Turn.Emit(new AgentActivity(
            itemId, entry.Kind, entry.Title, AgentActivityStatus.Running, AgentJson.Cap(entry.Output.ToString())));
    }

    private void OnTurnCompleted(TurnState state, JsonNode? turn)
    {
        var failure = turn.Get("error");

        switch (turn.Text("status"))
        {
            case "interrupted":
                state.Turn.End(AgentTurnEnd.Cancelled);
                break;

            case "failed":
                var message = failure.Text("message") ?? state.LastError ?? Localizer.Get(StringKeys.AgentSessionDisconnected);
                state.Turn.End(AgentTurnEnd.Failed, failure.Text("additionalDetails") is { Length: > 0 } more ? $"{message} {more}" : message);
                break;

            default:
                state.Turn.End(AgentTurnEnd.Completed);
                break;
        }
    }

    private void OnLoginCompleted(JsonNode? parameters)
    {
        var loginId = parameters.Text("loginId") ?? "";
        TaskCompletionSource<string?>? result;

        lock (_gate)
        {
            if (!_loginResults.Remove(loginId, out result)) return;
        }

        result.TrySetResult(parameters.Flag("success") ? null : parameters.Text("error") ?? "failed");
    }

    private static AgentPlanStep PlanStepOf(JsonNode step) => new(
        step.Text("step") ?? "",
        step.Text("status") switch
        {
            "completed" => AgentPlanStepStatus.Completed,
            "inProgress" => AgentPlanStepStatus.InProgress,
            _ => AgentPlanStepStatus.Pending
        });

    private sealed record ItemDescription(
        AgentActivityKind Kind, string Title, AgentActivityStatus Status, string Detail);

    private static ItemDescription? Describe(JsonNode? item)
    {
        var status = item.Text("status") switch
        {
            "completed" => AgentActivityStatus.Succeeded,
            "failed" or "declined" => AgentActivityStatus.Failed,
            _ => AgentActivityStatus.Running
        };

        switch (item.Text("type"))
        {
            case "commandExecution":
                if (status == AgentActivityStatus.Succeeded && (item.Number("exitCode") ?? 0) != 0)
                    status = AgentActivityStatus.Failed;

                return new ItemDescription(
                    KindOfCommand(item), item.Text("command") ?? "", status, AgentJson.Cap(item.Text("aggregatedOutput") ?? ""));

            case "fileChange":
                var changes = item.Items("changes");
                var title = string.Join(", ", changes.Select(change => Path.GetFileName(change.Text("path") ?? "")));
                var diff = string.Join("\n", changes.Select(change => $"--- {change.Text("path")}\n{change.Text("diff")}"));

                return new ItemDescription(AgentActivityKind.Edit, title, status, AgentJson.Cap(diff));

            case "mcpToolCall":
                return new ItemDescription(
                    AgentActivityKind.Tool, $"{item.Text("server")}/{item.Text("tool")}", status, McpResultText(item));

            case "dynamicToolCall":
                return new ItemDescription(AgentActivityKind.Tool, item.Text("tool") ?? "", status, "");

            case "webSearch":
                return new ItemDescription(AgentActivityKind.Search, item.Text("query") ?? "", status, "");

            default:
                return null;
        }
    }

    private static AgentActivityKind KindOfCommand(JsonNode? item)
    {
        var types = item.Items("commandActions").Select(action => action.Text("type")).ToList();

        if (types.Count == 0) return AgentActivityKind.Execute;
        if (types.All(type => type == "read")) return AgentActivityKind.Read;
        if (types.All(type => type is "search" or "listFiles")) return AgentActivityKind.Search;

        return AgentActivityKind.Execute;
    }

    private static string McpResultText(JsonNode? item)
    {
        if (item.Get("error").Text("message") is { } error) return error;

        var content = item.Get("result").Items("content").Select(part => part.Text("text")).OfType<string>();

        return AgentJson.Cap(string.Join("\n", content));
    }

    private async Task<JsonNode?> HandleRequestAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        switch (method)
        {
            case "item/commandExecution/requestApproval":
                return await ApproveCommandAsync(parameters, cancellation).ConfigureAwait(false);

            case "item/fileChange/requestApproval":
                return await ApproveFileChangeAsync(parameters, cancellation).ConfigureAwait(false);

            case "item/permissions/requestApproval":
                return await ApprovePermissionsAsync(parameters, cancellation).ConfigureAwait(false);

            case "mcpServer/elicitation/request":
                return await AnswerElicitationAsync(parameters, cancellation).ConfigureAwait(false);

            default:
                throw new AgentRpcException(-32601, $"Method not found: {method}");
        }
    }

    private async Task<JsonNode?> ApproveCommandAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var state = _turnState;
        var command = parameters.Text("command") ?? "";
        var detail = string.Join("\n", new[] { parameters.Text("reason"), parameters.Text("cwd") }.Where(line => !string.IsNullOrEmpty(line)));

        // A confirmation that must come from a person offers no "for the session".
        var isPlain = parameters.Text("kind") is null or "command" or "writeStdin";
        AgentPermission[] choices = isPlain
            ? [AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject]
            : [AgentPermission.AllowOnce, AgentPermission.Reject];

        var answer = await AskAsync(
            state, parameters.Text("approvalId") ?? parameters.Text("itemId") ?? "", AgentActivityKind.Execute, command, detail, choices, cancellation)
            .ConfigureAwait(false);

        return new JsonObject { ["decision"] = DecisionOf(answer, state) };
    }

    private async Task<JsonNode?> ApproveFileChangeAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var state = _turnState;
        var itemId = parameters.Text("itemId") ?? "";
        string title;

        lock (_gate) title = _items.TryGetValue(itemId, out var item) ? item.Title : "";

        var detail = string.Join("\n", new[] { parameters.Text("reason"), parameters.Text("grantRoot") }.Where(line => !string.IsNullOrEmpty(line)));

        var answer = await AskAsync(
            state, itemId, AgentActivityKind.Edit, title, detail,
            [AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject], cancellation)
            .ConfigureAwait(false);

        return new JsonObject { ["decision"] = DecisionOf(answer, state) };
    }

    private async Task<JsonNode?> ApprovePermissionsAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var state = _turnState;
        var requested = parameters.Get("permissions");

        var answer = await AskAsync(
            state, parameters.Text("itemId") ?? "", AgentActivityKind.Tool,
            Localizer.Get(StringKeys.AgentSessionExtraPermissions),
            $"{parameters.Text("reason")}\n{requested?.ToJsonString()}".Trim(),
            [AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject], cancellation)
            .ConfigureAwait(false);

        var granted = answer == AgentPermission.Reject ? new JsonObject() : requested.Copy() ?? new JsonObject();

        return new JsonObject
        {
            ["permissions"] = granted,
            ["scope"] = answer == AgentPermission.AllowForSession ? "session" : "turn"
        };
    }

    /// <summary>
    /// An MCP server asks for approval (Codex asks this way before it calls a
    /// tool the user has not allowed) or for input. A form with fields cannot be
    /// shown yet, and is declined rather than left waiting.
    /// </summary>
    private async Task<JsonNode?> AnswerElicitationAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var state = _turnState;
        var hasFields = parameters.Get("requestedSchema").Object("properties") is { Count: > 0 };
        var isUrl = parameters.Text("mode") == "url";

        if (hasFields || isUrl) return new JsonObject { ["action"] = "decline", ["content"] = null };

        var answer = await AskAsync(
            state, parameters.Text("elicitationId") ?? parameters.Text("serverName") ?? "", AgentActivityKind.Tool,
            parameters.Text("serverName") ?? "", parameters.Text("message") ?? "",
            [AgentPermission.AllowOnce, AgentPermission.Reject], cancellation)
            .ConfigureAwait(false);

        var action = answer == AgentPermission.Reject ? (state?.Turn.IsCancelling == true ? "cancel" : "decline") : "accept";

        return new JsonObject { ["action"] = action, ["content"] = null };
    }

    private static async Task<AgentPermission> AskAsync(
        TurnState? state,
        string id,
        AgentActivityKind kind,
        string title,
        string detail,
        IReadOnlyList<AgentPermission> choices,
        CancellationToken cancellation)
    {
        if (state is null || state.Turn.IsEnded) return AgentPermission.Reject;

        var request = state.Turn.Ask(new AgentPermissionRequest(id, kind, title, detail, choices));

        return await request.Answer.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private static string DecisionOf(AgentPermission answer, TurnState? state) => answer switch
    {
        AgentPermission.AllowOnce => "accept",
        AgentPermission.AllowForSession => "acceptForSession",
        _ => state?.Turn.IsCancelling == true ? "cancel" : "decline"
    };

    protected override async ValueTask DisposeCoreAsync() => await _connection.DisposeAsync().ConfigureAwait(false);

    private sealed class ItemState
    {
        public AgentActivityKind Kind { get; set; } = AgentActivityKind.Tool;

        public string Title { get; set; } = "";

        public bool HadDeltas { get; set; }

        public StringBuilder Output { get; } = new();
    }

    private sealed class TurnState(AgentTurn turn)
    {
        public AgentTurn Turn { get; } = turn;

        public TaskCompletionSource<string> TurnId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? LastError { get; set; }
    }
}
