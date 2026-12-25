using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>`codex app-server` played by a test; the message shapes are the ones its own generated schema describes.</summary>
public sealed class AgentSessionCodexTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(400);

    private static CodexAppServerSession Create(FakeAgent agent, string? resumeId = null) =>
        new(agent.Transport, new CodexSessionOptions("/work", ResumeId: resumeId, InterruptTimeout: Quick));

    /// <summary>Answers the handshake and returns what the session asked when it opened the thread.</summary>
    private static async Task<JsonObject> HandshakeAsync(FakeAgent agent, bool signedIn = true)
    {
        agent.Respond(await agent.ReadMethodAsync("initialize"), new JsonObject { ["userAgent"] = "fake" });
        await agent.ReadMethodAsync("initialized");

        agent.Respond(
            await agent.ReadMethodAsync("account/read"),
            new JsonObject
            {
                ["account"] = signedIn ? new JsonObject { ["type"] = "chatgpt" } : null,
                ["requiresOpenaiAuth"] = true
            });

        if (!signedIn) return [];

        var thread = await agent.ReadMethodAsync("thread/start");
        agent.Respond(thread, new JsonObject { ["thread"] = new JsonObject { ["id"] = "thr_1" }, ["model"] = "gpt-x" });

        var models = await agent.ReadMethodAsync("model/list");
        agent.Respond(models, new JsonObject
        {
            ["data"] = new JsonArray(
                new JsonObject { ["id"] = "gpt-x", ["model"] = "gpt-x", ["displayName"] = "GPT X", ["hidden"] = false },
                new JsonObject { ["id"] = "secret", ["model"] = "secret", ["displayName"] = "Secret", ["hidden"] = true })
        });

        return (JsonObject)thread["params"]!;
    }

    private static async Task<JsonObject> StartTurnAsync(FakeAgent agent)
    {
        var request = await agent.ReadMethodAsync("turn/start");
        agent.Respond(request, new JsonObject { ["turn"] = new JsonObject { ["id"] = "turn_1" } });
        agent.Notify("turn/started", new JsonObject { ["threadId"] = "thr_1", ["turn"] = new JsonObject { ["id"] = "turn_1" } });

        return request;
    }

    private static JsonObject Delta(string method, string text) => new()
    {
        ["threadId"] = "thr_1", ["turnId"] = "turn_1", ["itemId"] = "msg_1", ["delta"] = text
    };

    private static void Complete(FakeAgent agent, string status, string? error = null) =>
        agent.Notify("turn/completed", new JsonObject
        {
            ["threadId"] = "thr_1",
            ["turn"] = new JsonObject
            {
                ["id"] = "turn_1",
                ["status"] = status,
                ["error"] = error is null ? null : new JsonObject { ["message"] = error }
            }
        });

    [Fact]
    public async Task The_thread_starts_read_only_with_the_instructions_and_models_are_listed()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        var parameters = await HandshakeAsync(agent);
        var info = await start;

        Assert.Equal("read-only", (string?)parameters["sandbox"]);
        Assert.Equal("/work", (string?)parameters["cwd"]);
        Assert.Contains("basalt", (string?)parameters["developerInstructions"]);
        Assert.Equal("thr_1", info.SessionId);
        Assert.Equal("gpt-x", info.CurrentModelId);
        Assert.Equal([new AgentModel("gpt-x", "GPT X")], info.Models);
        Assert.Same(info, await session.StartAsync(default));
    }

    [Fact]
    public async Task Initialize_names_the_client_and_is_followed_by_initialized()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        _ = session.StartAsync(default);
        var initialize = await agent.ReadAsync();

        Assert.Equal("initialize", (string?)initialize["method"]);
        Assert.Equal("basalt_ide", (string?)initialize["params"]!["clientInfo"]!["name"]);
        Assert.Equal("Basalt", (string?)initialize["params"]!["clientInfo"]!["title"]);
        Assert.Null(initialize["jsonrpc"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task A_turn_streams_text_activities_and_a_plan_in_order_whatever_the_chunking(int? chunkSize)
    {
        var agent = new FakeAgent { ChunkSize = chunkSize };
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        var collected = session.CollectAsync("explain");
        var request = await StartTurnAsync(agent);

        agent.Notify("item/reasoning/summaryTextDelta", Delta("", "thinking"));
        agent.Notify("item/started", new JsonObject
        {
            ["threadId"] = "thr_1",
            ["item"] = new JsonObject { ["id"] = "cmd_1", ["type"] = "commandExecution", ["command"] = "dir", ["status"] = "inProgress", ["commandActions"] = new JsonArray() }
        });
        agent.Notify("item/commandExecution/outputDelta", new JsonObject { ["threadId"] = "thr_1", ["itemId"] = "cmd_1", ["delta"] = "a.vb\n" });
        agent.Notify("item/agentMessage/delta", Delta("", "Hello "));
        agent.Notify("item/agentMessage/delta", Delta("", "world"));
        agent.Notify("turn/plan/updated", new JsonObject
        {
            ["threadId"] = "thr_1",
            ["plan"] = new JsonArray(new JsonObject { ["step"] = "Do it", ["status"] = "inProgress" })
        });
        agent.Notify("item/completed", new JsonObject
        {
            ["threadId"] = "thr_1",
            ["item"] = new JsonObject { ["id"] = "cmd_1", ["type"] = "commandExecution", ["command"] = "dir", ["status"] = "completed", ["exitCode"] = 0, ["aggregatedOutput"] = "a.vb\n", ["commandActions"] = new JsonArray() }
        });
        agent.Notify("some/unknown/notification", new JsonObject { ["threadId"] = "thr_1" });
        Complete(agent, "completed");

        var events = await collected;

        Assert.Equal("explain", (string?)request["params"]!["input"]![0]!["text"]);
        Assert.Equal(new AgentThoughtDelta("thinking"), events[0]);
        Assert.Equal(new AgentActivity("cmd_1", AgentActivityKind.Execute, "dir", AgentActivityStatus.Running), events[1]);
        Assert.Equal(new AgentActivity("cmd_1", AgentActivityKind.Execute, "dir", AgentActivityStatus.Running, "a.vb\n"), events[2]);
        Assert.Equal(new AgentTextDelta("Hello "), events[3]);
        Assert.Equal(new AgentTextDelta("world"), events[4]);
        Assert.Equal(AgentPlanStepStatus.InProgress, Assert.IsType<AgentPlan>(events[5]).Steps[0].Status);
        Assert.Equal(new AgentActivity("cmd_1", AgentActivityKind.Execute, "dir", AgentActivityStatus.Succeeded, "a.vb\n"), events[6]);
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), events[^1]);
        Assert.Equal(8, events.Count);
    }

    [Theory]
    [InlineData(AgentPermission.AllowOnce, "accept")]
    [InlineData(AgentPermission.AllowForSession, "acceptForSession")]
    [InlineData(AgentPermission.Reject, "decline")]
    public async Task A_command_approval_is_shown_and_the_answer_goes_back(AgentPermission answer, string decision)
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        var turn = session.UntilPermissionAsync("run it");
        await StartTurnAsync(agent);

        // The agent asks the IDE; its id is its own.
        agent.Send(new JsonObject
        {
            ["id"] = 77,
            ["method"] = "item/commandExecution/requestApproval",
            ["params"] = new JsonObject { ["threadId"] = "thr_1", ["turnId"] = "turn_1", ["itemId"] = "cmd_9", ["command"] = "rm -rf bin", ["reason"] = "needs the network" }
        });

        var (_, request, rest) = await turn;
        Assert.Equal(AgentActivityKind.Execute, request.Kind);
        Assert.Equal("rm -rf bin", request.Title);
        Assert.Contains("needs the network", request.Detail);
        Assert.Equal([AgentPermission.AllowOnce, AgentPermission.AllowForSession, AgentPermission.Reject], request.Choices);

        Assert.True(request.TryAnswer(answer));
        Assert.False(request.TryAnswer(AgentPermission.AllowOnce));

        var response = await agent.ReadAsync();
        Assert.Equal(77, (int)response["id"]!);
        Assert.Equal(decision, (string?)response["result"]!["decision"]);

        Complete(agent, "completed");
        Assert.IsType<AgentTurnEnded>((await rest.DrainAsync())[^1]);
    }

    [Fact]
    public async Task Cancelling_while_a_permission_is_open_rejects_it_interrupts_and_the_session_stays_usable()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        using var cancellation = new CancellationTokenSource();
        var turn = session.UntilPermissionAsync("run it", cancellation.Token);
        await StartTurnAsync(agent);
        agent.Send(new JsonObject
        {
            ["id"] = 5,
            ["method"] = "item/fileChange/requestApproval",
            ["params"] = new JsonObject { ["threadId"] = "thr_1", ["turnId"] = "turn_1", ["itemId"] = "fc_1" }
        });

        var (_, request, rest) = await turn;
        Assert.Equal(AgentActivityKind.Edit, request.Kind);

        await cancellation.CancelAsync();

        Assert.Equal(AgentPermission.Reject, await request.Answer.WaitAsync(TimeSpan.FromSeconds(5)));
        JsonObject message;
        JsonObject? interrupt = null;
        JsonObject? response = null;

        // The two go out at about the same time, in either order.
        while (interrupt is null || response is null)
        {
            message = await agent.ReadAsync();
            if ((string?)message["method"] == "turn/interrupt") interrupt = message;
            else if (message["result"] is not null) response = message;
        }

        Assert.Equal("cancel", (string?)response["result"]!["decision"]);
        Assert.Equal("turn_1", (string?)interrupt["params"]!["turnId"]);
        agent.Respond(interrupt, null);
        Complete(agent, "interrupted");

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled), (await rest.DrainAsync())[^1]);

        var next = session.CollectAsync("again");
        await agent.ReadMethodAsync("turn/start");
        Assert.False(next.IsCompleted);
    }

    [Fact]
    public async Task An_agent_that_ignores_the_interrupt_does_not_keep_the_panel_waiting()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        using var cancellation = new CancellationTokenSource();
        var collected = session.CollectAsync("slow", cancellation.Token);
        await StartTurnAsync(agent);
        await cancellation.CancelAsync();

        var events = await collected.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled, IsProgramStuck: true), events[^1]);
    }

    [Fact]
    public async Task A_program_that_dies_mid_turn_ends_it_with_what_it_said()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        var collected = session.CollectAsync("go");
        await StartTurnAsync(agent);
        agent.Notify("item/agentMessage/delta", Delta("", "partial"));
        agent.WriteError("panic: out of memory");
        agent.Crash();

        var events = await collected;
        var ended = Assert.IsType<AgentTurnEnded>(events[^1]);

        Assert.Equal(new AgentTextDelta("partial"), events[0]);
        Assert.Equal(AgentTurnEnd.Failed, ended.Reason);
        Assert.Contains("out of memory", ended.Message);
    }

    [Fact]
    public async Task A_failed_turn_reports_the_agents_own_words()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        var collected = session.CollectAsync("go");
        await StartTurnAsync(agent);
        Complete(agent, "failed", "usage limit reached");

        var ended = Assert.IsType<AgentTurnEnded>((await collected)[^1]);
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Failed, "usage limit reached"), ended);
    }

    [Fact]
    public async Task Requests_the_IDE_does_not_handle_get_an_error_and_never_a_silence()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        agent.Send(new JsonObject { ["id"] = "x-1", ["method"] = "item/tool/requestUserInput", ["params"] = new JsonObject() });
        agent.Send(new JsonObject { ["id"] = 9, ["method"] = "something/new", ["params"] = new JsonObject() });

        var first = await agent.ReadAsync();
        var second = await agent.ReadAsync();

        Assert.Equal("x-1", (string?)first["id"]);
        Assert.Equal(-32601, (int)first["error"]!["code"]!);
        Assert.Equal(9, (int)second["id"]!);
    }

    [Fact]
    public async Task Without_an_account_the_session_asks_to_sign_in_and_the_login_goes_through_the_program()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var start = session.StartAsync(default);
        await HandshakeAsync(agent, signedIn: false);
        var needed = await Assert.ThrowsAsync<AgentSignInRequiredException>(() => start);
        Assert.Contains("ChatGPT", needed.Message);

        var login = session.BeginSignInAsync(default);
        var request = await agent.ReadMethodAsync("account/login/start");
        Assert.Equal("chatgpt", (string?)request["params"]!["type"]);
        agent.Respond(request, new JsonObject { ["type"] = "chatgpt", ["loginId"] = "login_1", ["authUrl"] = "https://auth.example/login" });

        var flow = await login;
        Assert.Equal("https://auth.example/login", flow.Url);

        agent.Notify("account/login/completed", new JsonObject { ["loginId"] = "login_1", ["success"] = true });
        Assert.Null(await flow.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_sign_in_can_be_cancelled()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);

        var login = session.BeginSignInAsync(default);
        agent.Respond(await agent.ReadMethodAsync("initialize"), new JsonObject());
        await agent.ReadMethodAsync("initialized");
        agent.Respond(await agent.ReadMethodAsync("account/login/start"), new JsonObject { ["loginId"] = "login_2", ["authUrl"] = "https://auth.example/2" });
        var flow = await login;

        var cancel = flow.CancelAsync();
        var request = await agent.ReadMethodAsync("account/login/cancel");
        agent.Respond(request, new JsonObject { ["status"] = "canceled" });
        await cancel;

        Assert.Equal("login_2", (string?)request["params"]!["loginId"]);
        Assert.Equal("cancelled", await flow.Completion);
    }

    [Fact]
    public async Task A_chosen_model_goes_with_the_next_turn_and_an_unknown_one_is_refused()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        await Assert.ThrowsAsync<ArgumentException>(() => session.SelectModelAsync("nope", default));
        await session.SelectModelAsync("gpt-x", default);

        var collected = session.CollectAsync("go");
        var request = await StartTurnAsync(agent);
        Complete(agent, "completed");
        await collected;

        Assert.Equal("gpt-x", (string?)request["params"]!["model"]);
    }

    [Fact]
    public async Task A_second_prompt_while_one_runs_is_refused()
    {
        var agent = new FakeAgent();
        await using var session = Create(agent);
        var start = session.StartAsync(default);
        await HandshakeAsync(agent);
        await start;

        var first = session.CollectAsync("one");
        await StartTurnAsync(agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CollectAsync("two"));

        Complete(agent, "completed");
        await first;
    }
}
