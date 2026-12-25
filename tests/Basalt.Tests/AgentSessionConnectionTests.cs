using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

public sealed class AgentSessionConnectionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1000)]
    public async Task A_response_split_anywhere_still_answers_its_request(int chunkSize)
    {
        var agent = new FakeAgent { ChunkSize = chunkSize };
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.JsonRpc);
        connection.Start();

        var request = connection.RequestAsync("ping", new JsonObject { ["text"] = "héllo — 日本語 😀" }, default);
        var sent = await agent.ReadAsync();
        agent.Respond(sent, new JsonObject { ["echo"] = (string?)sent["params"]!["text"] });

        Assert.Equal("héllo — 日本語 😀", (string?)(await request)!["echo"]);
        Assert.Equal("2.0", (string?)sent["jsonrpc"]);
    }

    [Fact]
    public async Task What_is_written_is_utf8_without_a_byte_order_mark_and_one_line_each()
    {
        var output = new MemoryPipe();
        var input = new MemoryPipe();
        await using var connection = new JsonLineConnection(new StreamAgentTransport(output.Reader, input.Writer), JsonLineDialect.JsonRpcWithoutVersion);
        connection.Start();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(number =>
            connection.NotifyAsync("n", new JsonObject { ["number"] = number, ["text"] = "é" }, default)));

        var buffer = new byte[4096];
        var read = await input.Reader.ReadAsync(buffer);
        var text = Encoding.UTF8.GetString(buffer, 0, read);

        Assert.NotEqual(0xEF, buffer[0]);
        Assert.Equal('{', (char)buffer[0]);
        Assert.DoesNotContain("jsonrpc", text);
        Assert.All(text.TrimEnd('\n').Split('\n').Take(3), line => Assert.NotNull(JsonNode.Parse(line)));
    }

    [Fact]
    public async Task Lines_that_are_not_messages_are_ignored()
    {
        var agent = new FakeAgent();
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.JsonRpc);
        var received = new List<string>();
        connection.NotificationHandler = (method, _) => received.Add(method);
        connection.Start();

        agent.SendText("Welcome to the agent!\n\n[1,2,3]\n{broken\n");
        agent.Notify("real", null);

        var request = connection.RequestAsync("ping", null, default);
        agent.Respond(await agent.ReadAsync(), null);
        await request;

        Assert.Equal(["real"], received);
    }

    [Fact]
    public async Task A_request_the_handler_cannot_answer_gets_an_error_response()
    {
        var agent = new FakeAgent();
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.JsonRpc);
        connection.Start();

        agent.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "abc", ["method"] = "who/knows" });
        var answer = await agent.ReadAsync();

        Assert.Equal("abc", (string?)answer["id"]);
        Assert.Equal(-32601, (int)answer["error"]!["code"]!);
    }

    [Fact]
    public async Task When_the_program_leaves_pending_requests_fail_with_its_last_words_and_never_a_secret()
    {
        var agent = new FakeAgent();
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.JsonRpc) { Secrets = ["s3cret-token"] };
        connection.Start();

        var request = connection.RequestAsync("ping", null, default);
        await agent.ReadAsync();
        agent.WriteError("error: bad token s3cret-token");
        agent.Crash();

        var failure = await Assert.ThrowsAsync<AgentConnectionClosedException>(() => request);

        Assert.Contains("bad token", failure.Message);
        Assert.DoesNotContain("s3cret-token", failure.Message);
        Assert.Contains("***", failure.Message);
        await Assert.ThrowsAsync<AgentConnectionClosedException>(() => connection.RequestAsync("again", null, default));
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_ends_the_connection_instead_of_filling_memory()
    {
        var agent = new FakeAgent();
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.JsonRpc, maxLineBytes: 1024);
        connection.Start();

        var request = connection.RequestAsync("ping", null, default);
        await agent.ReadAsync();
        agent.SendText(new string('x', 5000) + "\n");

        var failure = await Assert.ThrowsAsync<AgentConnectionClosedException>(() => request);
        Assert.Contains("longer than", failure.Message);
    }

    [Fact]
    public async Task Raw_lines_are_handed_over_as_they_are()
    {
        var agent = new FakeAgent();
        await using var connection = new JsonLineConnection(agent.Transport, JsonLineDialect.Raw);
        var lines = new List<string?>();
        connection.OtherMessageHandler = line => lines.Add((string?)line["type"]);
        connection.Start();

        agent.Send(new JsonObject { ["type"] = "result", ["result"] = "text", ["id"] = 1 });
        agent.Send(new JsonObject { ["type"] = "system" });
        await Task.Delay(200);

        Assert.Equal(["result", "system"], lines);
    }

    [Fact]
    public async Task Disposing_a_real_program_leaves_no_process_not_even_the_ones_it_started()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses /bin/sh.");

        // The shell starts a sleeping child and prints its id, then ignores its input.
        var launch = new AgentLaunch(
            "/bin/sh", ["-c", "sleep 300 & echo $!; trap '' HUP; while true; do sleep 1; done"],
            Path.GetTempPath(), new Dictionary<string, string>());
        var transport = ProcessAgentTransport.Start(launch);
        var shell = transport.ProcessId;

        using var reader = new StreamReader(transport.Output);
        var child = int.Parse((await reader.ReadLineAsync())!);

        Assert.True(IsRunning(shell));
        Assert.True(IsRunning(child));

        await transport.DisposeAsync();

        Assert.True(await WaitUntilGoneAsync(shell), "The program is still running.");
        Assert.True(await WaitUntilGoneAsync(child), "A process the program started is still running.");
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntilGoneAsync(int id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!IsRunning(id)) return true;
            await Task.Delay(50);
        }

        return false;
    }
}
