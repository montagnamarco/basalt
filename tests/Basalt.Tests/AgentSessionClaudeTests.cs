using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>The `claude` program in stream-json mode, played by a test and, where installed, the real one against a local fake API.</summary>
public sealed class AgentSessionClaudeTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(400);

    private static readonly Dictionary<string, string> SubscriptionEnvironment = new()
    {
        ["PATH"] = "/usr/bin:/bin",
        ["HOME"] = "/home/someone",
        ["ANTHROPIC_AUTH_TOKEN"] = "bearer-from-somewhere",
        ["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-subscription",
        ["CLAUDE_CODE_OAUTH_REFRESH_TOKEN"] = "refresh",
        ["CLAUDE_CODE_SESSION_ACCESS_TOKEN"] = "session",
        ["ANTHROPIC_PROFILE"] = "work",
        ["ANTHROPIC_BASE_URL"] = "http://elsewhere.example",
        ["CLAUDE_CONFIG_DIR"] = "/home/someone/.claude",
        ["CLAUDE_CODE_USE_BEDROCK"] = "1",
        ["ANTHROPIC_API_KEY"] = "the-users-other-key"
    };

    private static ClaudeSessionOptions Options(string key = "sk-ant-test", string? resume = null) => new(
        "/work", key, "/ide/claude-config",
        new AgentMcpEndpoint("http://127.0.0.1:9/mcp", "TOKEN"), ["read_file", "apply_edits"],
        ResumeId: resume, InterruptTimeout: Quick, StartTimeout: TimeSpan.FromSeconds(5));

    /// <summary>A session whose programs are fakes, in the order they were started.</summary>
    private sealed class Rig
    {
        public List<FakeAgent> Agents { get; } = [];

        public List<AgentLaunch> Launches { get; } = [];

        public ClaudeAgentSession Session { get; }

        public Rig(ClaudeSessionOptions options)
        {
            Session = new ClaudeAgentSession("claude", launch =>
            {
                var agent = new FakeAgent();
                Launches.Add(launch);
                Agents.Add(agent);
                return agent.Transport;
            }, options, SubscriptionEnvironment);
        }

        public FakeAgent Agent => Agents[^1];
    }

    private static async Task AnswerInitializeAsync(FakeAgent agent, string apiKeySource = "ANTHROPIC_API_KEY", string tokenSource = "none")
    {
        var request = await agent.ReadTypeAsync("control_request");
        Assert.Equal("initialize", (string?)request["request"]!["subtype"]);

        agent.Send(new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = request["request_id"]!.DeepClone(),
                ["response"] = new JsonObject
                {
                    ["account"] = new JsonObject { ["apiKeySource"] = apiKeySource, ["tokenSource"] = tokenSource },
                    ["models"] = new JsonArray(
                        new JsonObject { ["value"] = "default", ["displayName"] = "Default" },
                        new JsonObject { ["value"] = "sonnet", ["displayName"] = "Sonnet" })
                }
            }
        });
    }

    private static async Task<ClaudeAgentSession> StartedAsync(Rig rig)
    {
        var start = rig.Session.StartAsync(default);
        while (rig.Agents.Count == 0) await Task.Delay(5);
        await AnswerInitializeAsync(rig.Agent);
        await start;

        return rig.Session;
    }

    private static JsonObject Stream(JsonObject streamEvent, string messageId = "msg_1") => new()
    {
        ["type"] = "stream_event", ["event"] = streamEvent, ["parent_tool_use_id"] = null, ["api_message_id"] = messageId
    };

    private static JsonObject TextDelta(string text) => Stream(new JsonObject
    {
        ["type"] = "content_block_delta", ["index"] = 0,
        ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text }
    });

    private static JsonObject Result(string subtype = "success", bool isError = false, string? reason = "completed", string? text = null) => new()
    {
        ["type"] = "result", ["subtype"] = subtype, ["is_error"] = isError, ["terminal_reason"] = reason, ["result"] = text
    };

    private static JsonObject CanUseTool(string requestId, string tool, JsonObject input) => new()
    {
        ["type"] = "control_request",
        ["request_id"] = requestId,
        ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["tool_name"] = tool, ["input"] = input, ["description"] = "a description" }
    };

    [Fact]
    public async Task Without_a_key_no_program_starts_and_the_user_is_asked_for_one()
    {
        var rig = new Rig(Options(key: "  "));

        var failure = await Assert.ThrowsAsync<AgentSignInRequiredException>(() => rig.Session.StartAsync(default));
        await Assert.ThrowsAsync<AgentSignInRequiredException>(() => rig.Session.CollectAsync("hi"));

        Assert.Contains("API key", failure.Message);
        Assert.Empty(rig.Launches);
    }

    [Fact]
    public void The_program_gets_no_subscription_login_whatever_the_machine_has_set()
    {
        var launch = ClaudeLaunch.Create("claude", Options(), "11111111-1111-1111-1111-111111111111", resume: false, model: null, SubscriptionEnvironment);
        var environment = launch.Environment;

        Assert.True(launch.ReplaceEnvironment);
        Assert.Contains("--bare", launch.Arguments);
        Assert.Equal("sk-ant-test", environment["ANTHROPIC_API_KEY"]);
        Assert.Equal("/ide/claude-config", environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("TOKEN", environment["BASALT_AGENT_TOKEN"]);

        foreach (var name in new[]
        {
            "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_OAUTH_REFRESH_TOKEN",
            "CLAUDE_CODE_SESSION_ACCESS_TOKEN", "ANTHROPIC_PROFILE", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK"
        })
        {
            Assert.DoesNotContain(name, environment.Keys);
        }

        Assert.Equal("/usr/bin:/bin", environment["PATH"]);
        Assert.DoesNotContain(launch.Arguments, argument => argument.Contains("TOKEN") && !argument.Contains("${BASALT_AGENT_TOKEN}"));
        Assert.DoesNotContain(launch.Arguments, argument => argument.Contains("sk-ant"));
    }

    [Fact]
    public void A_conversation_is_started_with_an_id_and_resumed_by_it_and_edits_are_left_to_the_IDE()
    {
        var first = ClaudeLaunch.Arguments(Options(), "id-1", resume: false, model: null);
        var again = ClaudeLaunch.Arguments(Options(), "id-1", resume: true, model: "sonnet");

        Assert.Equal("id-1", first[first.ToList().IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--resume", first);
        Assert.Equal("id-1", again[again.ToList().IndexOf("--resume") + 1]);
        Assert.Equal("sonnet", again[again.ToList().IndexOf("--model") + 1]);
        Assert.Equal("Edit,Write,NotebookEdit", first[first.ToList().IndexOf("--disallowedTools") + 1]);
        Assert.Equal("mcp__basalt__read_file,mcp__basalt__apply_edits", first[first.ToList().IndexOf("--allowedTools") + 1]);
        Assert.Contains("--permission-prompt-tool", first);
    }

    [Fact]
    public async Task A_program_that_reports_a_subscription_is_stopped_before_any_prompt()
    {
        var rig = new Rig(Options());

        var start = rig.Session.StartAsync(default);
        while (rig.Agents.Count == 0) await Task.Delay(5);
        await AnswerInitializeAsync(rig.Agent, apiKeySource: "none", tokenSource: "claude.ai");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
        Assert.Contains("not using the API key", failure.Message);
    }

    [Fact]
    public async Task Models_come_from_the_program_and_the_session_id_is_the_one_the_program_was_given()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);
        var info = await session.StartAsync(default);

        Assert.Equal([new AgentModel("default", "Default"), new AgentModel("sonnet", "Sonnet")], info.Models);
        Assert.Equal("default", info.CurrentModelId);
        var launched = rig.Launches[0].Arguments;
        Assert.Equal(info.SessionId, launched[launched.ToList().IndexOf("--session-id") + 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public async Task Streamed_text_arrives_once_in_order_and_tools_become_activities(int? chunkSize)
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);
        rig.Agent.ChunkSize = chunkSize;

        var collected = session.CollectAsync("hello");
        var user = await rig.Agent.ReadTypeAsync("user");
        Assert.Equal("hello", (string?)user["message"]!["content"]![0]!["text"]);

        rig.Agent.Send(Stream(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }));
        rig.Agent.Send(TextDelta("Hel"));
        rig.Agent.Send(TextDelta("lo"));
        rig.Agent.Send(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = "msg_1",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "Hello" },
                    new JsonObject { ["type"] = "tool_use", ["id"] = "tu_1", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "dir" } })
            }
        });
        rig.Agent.Send(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "tu_1", ["content"] = "a.vb", ["is_error"] = false })
            }
        });
        rig.Agent.Send(new JsonObject { ["type"] = "rate_limit_event", ["x"] = 1 });
        rig.Agent.Send(Result());

        var events = await collected;

        Assert.Equal(new AgentTextDelta("Hel"), events[0]);
        Assert.Equal(new AgentTextDelta("lo"), events[1]);
        Assert.Equal(new AgentActivity("tu_1", AgentActivityKind.Execute, "dir", AgentActivityStatus.Running, "dir"), events[2]);
        Assert.Equal(new AgentActivity("tu_1", AgentActivityKind.Execute, "dir", AgentActivityStatus.Succeeded, "a.vb"), events[3]);
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), events[4]);
        Assert.Equal(5, events.Count);
    }

    [Theory]
    [InlineData(AgentPermission.AllowOnce)]
    [InlineData(AgentPermission.AllowForSession)]
    [InlineData(AgentPermission.Reject)]
    public async Task A_tool_permission_is_asked_in_the_panel_and_answered_on_the_stream(AgentPermission answer)
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        var turn = session.UntilPermissionAsync("run");
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(CanUseTool("req-1", "Bash", new JsonObject { ["command"] = "touch x" }));

        var (_, request, remaining) = await turn;
        Assert.Equal(AgentActivityKind.Execute, request.Kind);
        Assert.Equal("touch x", request.Title);
        request.TryAnswer(answer);

        var response = (await rig.Agent.ReadTypeAsync("control_response"))["response"]!;
        var decision = response["response"]!;

        Assert.Equal("req-1", (string?)response["request_id"]);
        Assert.Equal(answer == AgentPermission.Reject ? "deny" : "allow", (string?)decision["behavior"]);
        Assert.Equal(answer == AgentPermission.AllowForSession, decision["updatedPermissions"] is not null);
        if (answer != AgentPermission.Reject) Assert.Equal("touch x", (string?)decision["updatedInput"]!["command"]);

        rig.Agent.Send(Result());
        Assert.Equal(AgentTurnEnd.Completed, Assert.IsType<AgentTurnEnded>((await remaining.DrainAsync())[^1]).Reason);
    }

    [Fact]
    public async Task Interrupting_during_a_permission_denies_it_ends_the_turn_cancelled_and_the_next_prompt_works()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        using var cancellation = new CancellationTokenSource();
        var turn = session.UntilPermissionAsync("run", cancellation.Token);
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(CanUseTool("req-2", "Bash", new JsonObject { ["command"] = "touch x" }));
        var (_, request, remaining) = await turn;

        await cancellation.CancelAsync();
        Assert.Equal(AgentPermission.Reject, await request.Answer.WaitAsync(TimeSpan.FromSeconds(5)));

        var interrupt = await rig.Agent.ReadTypeAsync("control_request");
        Assert.Equal("interrupt", (string?)interrupt["request"]!["subtype"]);
        rig.Agent.Send(Result("error_during_execution", isError: true, reason: "aborted_streaming"));

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled), (await remaining.DrainAsync())[^1]);

        var next = session.CollectAsync("again");
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(Result());
        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), (await next)[^1]);
        Assert.Single(rig.Launches);
    }

    [Fact]
    public async Task A_program_that_will_not_stop_is_dropped_and_the_next_prompt_resumes_the_conversation()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        using var cancellation = new CancellationTokenSource();
        var collected = session.CollectAsync("slow", cancellation.Token);
        await rig.Agent.ReadTypeAsync("user");
        await cancellation.CancelAsync();

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Cancelled, IsProgramStuck: true), (await collected.WaitAsync(TimeSpan.FromSeconds(10)))[^1]);

        var next = session.CollectAsync("again");
        while (rig.Agents.Count < 2) await Task.Delay(5);
        await AnswerInitializeAsync(rig.Agent);
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(Result());
        await next;

        var arguments = rig.Launches[1].Arguments;
        Assert.Equal((await session.StartAsync(default)).SessionId, arguments[arguments.ToList().IndexOf("--resume") + 1]);
    }

    [Fact]
    public async Task A_crash_mid_turn_ends_it_with_the_message_and_the_next_prompt_starts_again()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        var collected = session.CollectAsync("go");
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(TextDelta("par"));
        rig.Agent.WriteError("Segmentation fault");
        rig.Agent.Crash();

        var events = await collected;
        var ended = Assert.IsType<AgentTurnEnded>(events[^1]);
        Assert.Equal(AgentTurnEnd.Failed, ended.Reason);
        Assert.Contains("Segmentation fault", ended.Message);

        var next = session.CollectAsync("retry");
        while (rig.Agents.Count < 2) await Task.Delay(5);
        await AnswerInitializeAsync(rig.Agent);
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(Result());
        Assert.Equal(AgentTurnEnd.Completed, Assert.IsType<AgentTurnEnded>((await next)[^1]).Reason);
    }

    [Fact]
    public async Task A_refused_key_ends_the_turn_at_once_without_telling_the_user_to_log_in()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        var collected = session.CollectAsync("go");
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(new JsonObject { ["type"] = "system", ["subtype"] = "api_retry", ["attempt"] = 1, ["error_status"] = 401, ["error"] = "authentication_failed" });

        var ended = Assert.IsType<AgentTurnEnded>((await collected.WaitAsync(TimeSpan.FromSeconds(10)))[^1]);

        Assert.Equal(AgentTurnEnd.Failed, ended.Reason);
        Assert.Contains("refused the API key", ended.Message);
        Assert.DoesNotContain("/login", ended.Message);
    }

    [Fact]
    public async Task Requests_the_IDE_does_not_handle_are_answered_with_an_error()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        var collected = session.CollectAsync("go");
        await rig.Agent.ReadTypeAsync("user");
        rig.Agent.Send(new JsonObject { ["type"] = "control_request", ["request_id"] = "h-1", ["request"] = new JsonObject { ["subtype"] = "hook_callback" } });

        var response = (await rig.Agent.ReadTypeAsync("control_response"))["response"]!;
        Assert.Equal("error", (string?)response["subtype"]);
        Assert.Equal("h-1", (string?)response["request_id"]);

        rig.Agent.Send(Result());
        await collected;
    }

    [Fact]
    public async Task Choosing_a_model_tells_the_running_program()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);

        var select = session.SelectModelAsync("sonnet", default);
        var request = await rig.Agent.ReadTypeAsync("control_request");
        Assert.Equal("set_model", (string?)request["request"]!["subtype"]);
        Assert.Equal("sonnet", (string?)request["request"]!["model"]);
        rig.Agent.Send(new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = request["request_id"]!.DeepClone(), ["response"] = new JsonObject() }
        });
        await select;

        await Assert.ThrowsAsync<ArgumentException>(() => session.SelectModelAsync("gpt-9", default));
    }

    [Fact]
    public async Task The_real_program_answers_from_a_local_API_with_only_the_key_even_when_the_machine_offers_a_token()
    {
        var program = AgentProgram_FindClaude();
        Assert.SkipWhen(program is null, "Claude Code is not installed.");

        var home = Directory.CreateTempSubdirectory("basalt-claude-home-").FullName;
        var config = Directory.CreateTempSubdirectory("basalt-claude-config-").FullName;
        var work = Directory.CreateTempSubdirectory("basalt-claude-work-").FullName;
        await using var api = new FakeAnthropicServer();

        try
        {
            var options = new ClaudeSessionOptions(work, "sk-ant-dummy-0000", config, BaseUrl: api.Url, StartTimeout: TimeSpan.FromSeconds(60));
            var environment = new Dictionary<string, string>(SubscriptionEnvironment) { ["HOME"] = home, ["PATH"] = "/usr/bin:/bin" };
            await using var session = new ClaudeAgentSession(program!, launch => ProcessAgentTransport.Start(launch), options, environment);

            var events = await session.CollectAsync("say hello").WaitAsync(TimeSpan.FromSeconds(90));
            var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));

            Assert.Equal("Hello from the fake API.", text);
            Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), events[^1]);

            var messages = api.Requests.Where(request => request.Path.StartsWith("/v1/messages")).ToList();
            Assert.NotEmpty(messages);
            Assert.All(api.Requests, request => Assert.Null(request.Authorization));
            Assert.All(messages, request => Assert.Equal("sk-ant-dummy-0000", request.ApiKey));
        }
        finally
        {
            foreach (var folder in new[] { home, config, work })
            {
                try { Directory.Delete(folder, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string? AgentProgram_FindClaude() =>
        Basalt.Shell.Agents.AgentProgram.Find(Basalt.Shell.Agents.AgentKind.ClaudeCode);

    /// <remarks>Checked with the real program (2.1.358): told to resume a conversation it does not have, it exits at once.</remarks>
    [Fact]
    public async Task A_conversation_it_never_wrote_down_is_started_under_the_same_id()
    {
        var rig = new Rig(Options(resume: "0b1c"));

        var start = rig.Session.StartAsync(default);
        while (rig.Agents.Count == 0) await Task.Delay(5);
        rig.Agents[0].WriteError("No conversation found with session ID: 0b1c");
        rig.Agents[0].Crash();

        for (var attempt = 0; attempt < 1000 && rig.Agents.Count == 1; attempt++) await Task.Delay(5);
        Assert.Equal(2, rig.Agents.Count);
        await AnswerInitializeAsync(rig.Agents[1]);
        var info = await start.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("0b1c", info.SessionId);
        Assert.Equal(["--resume", "0b1c"], rig.Launches[0].Arguments.TakeLast(2));
        Assert.Equal(["--session-id", "0b1c"], rig.Launches[1].Arguments.TakeLast(2));
        await rig.Session.DisposeAsync();
    }

    /// <remarks>The program that failed to resume must not take with it the turn that waits for the second one.</remarks>
    [Fact]
    public async Task A_resume_refused_within_a_turn_does_not_fail_the_turn()
    {
        var rig = new Rig(Options());
        var session = await StartedAsync(rig);
        using var cancellation = new CancellationTokenSource();
        var stopped = session.CollectAsync("slow", cancellation.Token);
        await rig.Agent.ReadTypeAsync("user");
        await cancellation.CancelAsync();
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));

        var next = session.CollectAsync("again");
        for (var attempt = 0; attempt < 1000 && rig.Agents.Count < 2; attempt++) await Task.Delay(5);
        rig.Agents[1].Crash();
        for (var attempt = 0; attempt < 1000 && rig.Agents.Count < 3; attempt++) await Task.Delay(5);
        await AnswerInitializeAsync(rig.Agents[2]);
        await rig.Agents[2].ReadTypeAsync("user");
        rig.Agents[2].Send(Result());

        Assert.Equal(new AgentTurnEnded(AgentTurnEnd.Completed), (await next.WaitAsync(TimeSpan.FromSeconds(10)))[^1]);
        await session.DisposeAsync();
    }
}
