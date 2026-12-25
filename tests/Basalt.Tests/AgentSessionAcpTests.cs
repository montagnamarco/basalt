using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>An Agent Client Protocol (version 1) agent played by a test.</summary>
public sealed class AgentSessionAcpTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(400);

    private static AcpSession Create(FakeAgent agent, AgentMcpEndpoint? server = null, AgentFileReader? reader = null, string? automaticAuth = null) =>
        new(agent.Transport, new AcpSessionOptions(
            "Fake Agent", "/work", server ?? new AgentMcpEndpoint("http://127.0.0.1:9/mcp", "TOKEN"),
            ReadTextFile: reader, AutomaticAuthMethodId: automaticAuth, InterruptTimeout: Quick));

    private static async Task<JsonObject> InitializeAsync(FakeAgent agent, bool http = true, JsonArray? authMethods = null)
    {
        var request = await agent.ReadMethodAsync("initialize");
        agent.Respond(request, new JsonObject
        {
            ["protocolVersion"] = 1,
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = true,
                ["mcpCapabilities"] = new JsonObject { ["http"] = http }
            },
            ["authMethods"] = authMethods ?? new JsonArray()
        });

        return request;
    }

    private static async Task<JsonObject> NewSessionAsync(FakeAgent agent, JsonObject? extra = null)
    {
        var request = await agent.ReadMethodAsync("session/new");
        var result = new JsonObject { ["sessionId"] = "sess_1" };
        foreach (var (name, value) in (extra ?? []).ToList())
        {
            extra!.Remove(name);
            result[name] = value;
        }

        agent.Respond(request, result);

        return request;
    }

    private static async Task<AcpSession> StartedAsync(FakeAgent agent, AcpSession? existing = null)
    {
        var session = existing ?? Create(agent);
        var start = session.StartAsync(default);
        await InitializeAsync(agent);
        await NewSessionAsync(agent);
        await start;

        return session;
    }

    private static void Update(FakeAgent agent, JsonObject update) =>
        agent.Notify("session/update", new JsonObject { ["sessionId"] = "sess_1", ["update"] = update });

    private static JsonObject Chunk(string kind, string text) => new()
    {
        ["sessionUpdate"] = kind,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
    };

    [Fact]
    public async Task The_client_offers_file_reading_only_and_the_basalt_server_goes_with_its_token_in_a_header()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent, reader: (_, _, _, _) => Task.FromResult(""));

        var start = session.StartAsync(default);
        var initialize = await InitializeAsync(agent);
        var created = await NewSessionAsync(agent);
        await start;

        var capabilities = initialize["params"]!["clientCapabilities"]!;
        Assert.Equal("2.0", (string?)initialize["jsonrpc"]);
        Assert.Equal(1, (int)initialize["params"]!["protocolVersion"]!);
        Assert.True((bool)capabilities["fs"]!["readTextFile"]!);
        Assert.False((bool)capabilities["fs"]!["writeTextFile"]!);
        Assert.False((bool)capabilities["terminal"]!);

        var server = created["params"]!["mcpServers"]![0]!;
        Assert.Equal("/work", (string?)created["params"]!["cwd"]);
        Assert.Equal("http", (string?)server["type"]);
        Assert.Equal("basalt", (string?)server["name"]);
        Assert.Equal("Authorization", (string?)server["headers"]![0]!["name"]);
        Assert.Equal("Bearer TOKEN", (string?)server["headers"]![0]!["value"]);
        Assert.Null(session.McpNotice);
    }

    [Fact]
    public async Task An_agent_without_http_mcp_gets_no_server_and_the_user_is_told()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        await InitializeAsync(agent, http: false);
        var created = await NewSessionAsync(agent);
        await start;

        Assert.Empty((JsonArray)created["params"]!["mcpServers"]!);
        Assert.Contains("HTTP MCP", session.McpNotice);

        var collected = session.CollectAsync("hi");
        var prompt = await agent.ReadMethodAsync("session/prompt");
        agent.Respond(prompt, new JsonObject { ["stopReason"] = "end_turn" });
        var events = await collected;

        var notice = Assert.IsType<AgentActivity>(events[0]);
        Assert.Equal(AgentActivityStatus.Failed, notice.Status);
        Assert.Contains("HTTP MCP", notice.Title);
    }

    [Fact]
    public async Task A_model_option_gives_the_models_and_choosing_one_sets_it()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        await InitializeAsync(agent);
        await NewSessionAsync(agent, new JsonObject
        {
            ["configOptions"] = new JsonArray(
                new JsonObject { ["id"] = "mode", ["category"] = "mode", ["type"] = "select", ["currentValue"] = "ask", ["options"] = new JsonArray() },
                new JsonObject
                {
                    ["id"] = "model", ["category"] = "model", ["type"] = "select", ["currentValue"] = "fast",
                    ["options"] = new JsonArray(
                        new JsonObject { ["value"] = "fast", ["name"] = "Fast" },
                        new JsonObject
                        {
                            ["group"] = "big", ["name"] = "Big",
                            ["options"] = new JsonArray(new JsonObject { ["value"] = "smart", ["name"] = "Smart" })
                        })
                })
        });
        var info = await start;

        Assert.Equal("sess_1", info.SessionId);
        Assert.Equal("fast", info.CurrentModelId);
        Assert.Equal([new AgentModel("fast", "Fast"), new AgentModel("smart", "Smart")], info.Models);

        var select = session.SelectModelAsync("smart", default);
        var request = await agent.ReadMethodAsync("session/set_config_option");
        agent.Respond(request, new JsonObject { ["configOptions"] = new JsonArray() });
        await select;

        Assert.Equal("model", (string?)request["params"]!["configId"]);
        Assert.Equal("smart", (string?)request["params"]!["value"]);
    }

    [Fact]
    public async Task The_older_model_state_is_read_too()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        await InitializeAsync(agent);
        await NewSessionAsync(agent, new JsonObject
        {
            ["models"] = new JsonObject
            {
                ["currentModelId"] = "g-1",
                ["availableModels"] = new JsonArray(new JsonObject { ["modelId"] = "g-1", ["name"] = "G One" })
            }
        });
        var info = await start;

        Assert.Equal([new AgentModel("g-1", "G One")], info.Models);

        var select = session.SelectModelAsync("g-1", default);
        var request = await agent.ReadMethodAsync("session/set_model");
        agent.Respond(request, null);
        await select;

        Assert.Equal("g-1", (string?)request["params"]!["modelId"]);
    }

    [Fact]
    public async Task When_the_agent_requires_sign_in_its_own_instructions_are_what_the_user_reads()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        await InitializeAsync(agent, authMethods: new JsonArray(new JsonObject
        {
            ["id"] = "login", ["name"] = "Copilot login", ["description"] = "Run `copilot login` in a terminal.", ["type"] = "terminal"
        }));
        agent.Fail(await agent.ReadMethodAsync("session/new"), -32000, "Authentication required");

        var needed = await Assert.ThrowsAsync<AgentSignInRequiredException>(() => start);

        Assert.Contains("Run `copilot login` in a terminal.", needed.Message);
        Assert.Contains("Fake Agent", needed.Message);
    }

    [Fact]
    public async Task An_agent_driven_method_the_environment_supports_is_used_without_asking_the_user()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent, automaticAuth: "gemini-api-key");

        var start = session.StartAsync(default);
        await InitializeAsync(agent, authMethods: new JsonArray(new JsonObject { ["id"] = "gemini-api-key", ["name"] = "API key" }));
        agent.Fail(await agent.ReadMethodAsync("session/new"), -32000, "Authentication required");

        var authenticate = await agent.ReadMethodAsync("authenticate");
        Assert.Equal("gemini-api-key", (string?)authenticate["params"]!["methodId"]);
        agent.Respond(authenticate, null);
        await NewSessionAsync(agent);

        Assert.Equal("sess_1", (await start).SessionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task A_turn_streams_text_thoughts_and_tool_calls_whatever_the_chunking(int? chunkSize)
    {
        var agent = new FakeAgent { ChunkSize = chunkSize };
        await using var session = await StartedAsync(agent);

        var collected = session.CollectAsync("explain");
        var prompt = await agent.ReadMethodAsync("session/prompt");

        Update(agent, Chunk("agent_thought_chunk", "hmm"));
        Update(agent, new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["title"] = "Read Form1.vb", ["kind"] = "read", ["status"] = "pending" });
        Update(agent, new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t1", ["status"] = "completed",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Class Form1" } })
        });
        Update(agent, Chunk("agent_message_chunk", "Hello "));
        Update(agent, Chunk("agent_message_chunk", "there"));
        Update(agent, new JsonObject { ["sessionUpdate"] = "plan", ["entries"] = new JsonArray(new JsonObject { ["content"] = "Step", ["status"] = "pending", ["priority"] = "high" }) });
        Update(agent, new JsonObject { ["sessionUpdate"] = "from_the_future", ["x"] = 1 });
        agent.Notify("not/a/known/method", null);
        agent.Respond(prompt, new JsonObject { ["stopReason"] = "end_turn" });

        var events = await collected;

        Assert.Equal("explain", (string?)prompt["params"]!["prompt"]![0]!["text"]);
        Assert.Equal(new AgentThoughtDelta("hmm"), events[0]);
        Assert.Equal(new AgentActivity("t1", AgentActivityKind.Read, "Read Form1.vb", AgentActivityStatus.Running), events[1]);
        Assert.Equal(new AgentActivity("t1", AgentActivityKind.Read, "Read Form1.vb", AgentActivityStatus.Succeeded, "Class Form1"), events[2]);
        Assert.Equal(new AgentTextDelta("Hello "), events[3]);
        Assert.Equal(new AgentTextDelta("there"), events[4]);
        Assert.IsType<AgentPlan>(events[5]);
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), events[6]);
        Assert.Equal(7, events.Count);
    }

    [Theory]
    [InlineData(AgentPermission.AllowOnce, "allow-once")]
    [InlineData(AgentPermission.AllowForSession, "allow-always")]
    [InlineData(AgentPermission.Reject, "reject-once")]
    public async Task A_permission_request_maps_the_option_kinds_both_ways(AgentPermission answer, string optionId)
    {
        var agent = new FakeAgent();
        await using var session = await StartedAsync(agent);

        var turn = session.UntilPermissionAsync("edit it");
        var prompt = await agent.ReadMethodAsync("session/prompt");

        agent.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 40,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "sess_1",
                ["toolCall"] = new JsonObject { ["toolCallId"] = "t9", ["title"] = "Write a.vb", ["kind"] = "edit", ["rawInput"] = new JsonObject { ["path"] = "a.vb" } },
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow-once", ["name"] = "Allow", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "allow-always", ["name"] = "Always", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject-once", ["name"] = "No", ["kind"] = "reject_once" })
            }
        });

        var (_, request, remaining) = await turn;
        Assert.Equal(AgentActivityKind.Edit, request.Kind);
        Assert.Equal("Write a.vb", request.Title);
        Assert.Contains("a.vb", request.Detail);
        Assert.Equal([AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject], request.Choices);

        request.TryAnswer(answer);

        var response = await agent.ReadAsync();
        Assert.Equal(40, (int)response["id"]!);
        Assert.Equal("selected", (string?)response["result"]!["outcome"]!["outcome"]);
        Assert.Equal(optionId, (string?)response["result"]!["outcome"]!["optionId"]);

        agent.Respond(prompt, new JsonObject { ["stopReason"] = "end_turn" });
        Assert.Equal(AgentTurnEnd.Completed, Assert.IsType<AgentTurnEnded>((await remaining.DrainAsync())[^1]).Reason);
    }

    [Fact]
    public async Task Cancelling_during_a_permission_answers_cancelled_sends_cancel_and_the_next_prompt_works()
    {
        var agent = new FakeAgent();
        await using var session = await StartedAsync(agent);

        using var cancellation = new CancellationTokenSource();
        var turn = session.UntilPermissionAsync("edit it", cancellation.Token);
        var prompt = await agent.ReadMethodAsync("session/prompt");
        agent.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 41,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "sess_1",
                ["toolCall"] = new JsonObject { ["toolCallId"] = "t9", ["title"] = "Run it" },
                ["options"] = new JsonArray(new JsonObject { ["optionId"] = "ok", ["name"] = "Allow", ["kind"] = "allow_once" })
            }
        });

        var (_, request, remaining) = await turn;
        await cancellation.CancelAsync();

        Assert.Equal(AgentPermission.Reject, await request.Answer.WaitAsync(TimeSpan.FromSeconds(5)));

        JsonObject? answer = null;
        JsonObject? cancel = null;

        while (answer is null || cancel is null)
        {
            var message = await agent.ReadAsync();
            if ((string?)message["method"] == "session/cancel") cancel = message;
            else if (message["result"] is not null) answer = message;
        }

        Assert.Equal("cancelled", (string?)answer["result"]!["outcome"]!["outcome"]);
        Assert.Equal("sess_1", (string?)cancel["params"]!["sessionId"]);

        agent.Respond(prompt, new JsonObject { ["stopReason"] = "cancelled" });
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled), (await remaining.DrainAsync())[^1]);

        var next = session.CollectAsync("again");
        var second = await agent.ReadMethodAsync("session/prompt");
        agent.Respond(second, new JsonObject { ["stopReason"] = "end_turn" });
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), (await next)[^1]);
    }

    [Fact]
    public async Task Files_are_read_through_the_IDE_and_what_is_not_offered_is_refused()
    {
        var agent = new FakeAgent();
        (string Path, int? Line, int? Limit)? asked = null;
        await using var session = Create(agent, reader: (path, line, limit, _) =>
        {
            asked = (path, line, limit);
            return Task.FromResult("unsaved text");
        });

        var start = session.StartAsync(default);
        await InitializeAsync(agent);
        await NewSessionAsync(agent);
        await start;

        agent.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "fs/read_text_file",
            ["params"] = new JsonObject { ["sessionId"] = "sess_1", ["path"] = "/work/a.vb", ["line"] = 10, ["limit"] = 5 }
        });
        agent.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "fs/write_text_file",
            ["params"] = new JsonObject { ["sessionId"] = "sess_1", ["path"] = "/work/a.vb", ["content"] = "x" }
        });
        agent.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "terminal/create", ["params"] = new JsonObject() });

        var read = await agent.ReadAsync();
        var write = await agent.ReadAsync();
        var terminal = await agent.ReadAsync();

        Assert.Equal("unsaved text", (string?)read["result"]!["content"]);
        Assert.Equal(("/work/a.vb", 10, 5), asked);
        Assert.Equal(-32601, (int)write["error"]!["code"]!);
        Assert.Equal(-32601, (int)terminal["error"]!["code"]!);
    }

    [Fact]
    public async Task A_program_that_dies_mid_turn_ends_it_with_what_it_said()
    {
        var agent = new FakeAgent();
        await using var session = await StartedAsync(agent);

        var collected = session.CollectAsync("go");
        await agent.ReadMethodAsync("session/prompt");
        Update(agent, Chunk("agent_message_chunk", "half"));
        agent.WriteError("fatal: boom");
        agent.Crash();

        var events = await collected;
        var ended = Assert.IsType<AgentTurnEnded>(events[^1]);

        Assert.Equal(AgentTurnEnd.Failed, ended.Reason);
        Assert.Contains("boom", ended.Message);
    }

    [Theory]
    [InlineData("max_tokens", "output limit")]
    [InlineData("refusal", "refused")]
    public async Task A_stop_that_is_not_an_end_is_reported_as_a_failure_in_words(string stopReason, string words)
    {
        var agent = new FakeAgent();
        await using var session = await StartedAsync(agent);

        var collected = session.CollectAsync("go");
        agent.Respond(await agent.ReadMethodAsync("session/prompt"), new JsonObject { ["stopReason"] = stopReason });

        var ended = Assert.IsType<AgentTurnEnded>((await collected)[^1]);
        Assert.Equal(AgentTurnEnd.Failed, ended.Reason);
        Assert.Contains(words, ended.Message);
    }

    [Fact]
    public async Task A_resumed_session_loads_it_and_ignores_the_replayed_history()
    {
        var agent = new FakeAgent();
        await using var session = new AcpSession(agent.Transport, new AcpSessionOptions("Fake Agent", "/work", null, ResumeId: "sess_old"));

        var start = session.StartAsync(default);
        await InitializeAsync(agent);
        var load = await agent.ReadMethodAsync("session/load");
        agent.Notify("session/update", new JsonObject { ["sessionId"] = "sess_old", ["update"] = Chunk("agent_message_chunk", "old words") });
        agent.Respond(load, null);
        var info = await start;

        Assert.Equal("sess_old", (string?)load["params"]!["sessionId"]);
        Assert.Equal("sess_old", info.SessionId);
    }

    [Fact]
    public async Task A_version_the_client_does_not_speak_is_refused_in_words()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        agent.Respond(await agent.ReadMethodAsync("initialize"), new JsonObject { ["protocolVersion"] = 7 });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
        Assert.Contains("version 7", failure.Message);
    }
}
