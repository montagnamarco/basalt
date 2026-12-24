using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Basalt.Mcp;
using Basalt.Mcp.Protocol;

namespace Basalt.Tests;

/// <summary>What clients of both protocol generations rely on, and what OpenAI and Claude ask of a tool list.</summary>
public class McpProtocolTests
{
    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("1999-01-01", "2025-11-25")]
    public async Task Initialize_answers_with_a_version_that_has_a_handshake(string requested, string expected)
    {
        using var server = new McpTestServer();

        var body = await server.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = requested });

        Assert.Equal(expected, body["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Null(body["result"]!["resultType"]);
    }

    [Fact]
    public async Task A_stateless_request_is_answered_with_the_fields_its_revision_requires()
    {
        using var server = new McpTestServer();

        var discovered = (await server.RequestAsync("server/discover", isModern: true))["result"]!;
        var listed = (await server.RequestAsync("tools/list", isModern: true))["result"]!;

        Assert.Equal(McpProtocol.ModernVersion, discovered["supportedVersions"]![0]!.GetValue<string>());

        foreach (var result in new[] { discovered, listed })
        {
            Assert.Equal("complete", result["resultType"]!.GetValue<string>());
            Assert.Equal("private", result["cacheScope"]!.GetValue<string>());
            Assert.True(result["ttlMs"]!.GetValue<int>() > 0);
        }
    }

    [Fact]
    public async Task An_unknown_stateless_version_is_told_the_supported_ones()
    {
        using var server = new McpTestServer();
        var parameters = new JsonObject { ["_meta"] = new JsonObject { [McpProtocol.VersionKey] = "1900-01-01" } };

        var body = await server.RequestAsync("tools/list", parameters);

        Assert.Equal(McpProtocol.UnsupportedVersion, body["error"]!["code"]!.GetValue<int>());
        Assert.Contains(McpProtocol.ModernVersion, body["error"]!["data"]!["supported"]!.ToJsonString());
    }

    [Fact]
    public async Task Every_tool_is_described_the_way_both_vendors_accept()
    {
        using var server = new McpTestServer(McpPermissions.All);

        var tools = (await server.RequestAsync("tools/list"))["result"]!["tools"]!.AsArray();
        var names = tools.Select(tool => tool!["name"]!.GetValue<string>()).ToList();

        Assert.Equal(names.Distinct().Order(StringComparer.Ordinal), names);

        foreach (var tool in tools)
        {
            Assert.Matches(new Regex("^[a-zA-Z0-9_-]{1,64}$"), tool!["name"]!.GetValue<string>());
            Assert.Equal("object", tool["inputSchema"]!["type"]!.GetValue<string>());
            Assert.False(tool["inputSchema"]!["additionalProperties"]!.GetValue<bool>());

            var known = tool["inputSchema"]!["properties"]!.AsObject().Select(property => property.Key);
            var required = tool["inputSchema"]!["required"]!.AsArray().Select(name => name!.GetValue<string>());
            Assert.Subset(known.ToHashSet(), required.ToHashSet());

            foreach (var hint in new[] { "readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint" })
                Assert.NotNull(tool["annotations"]![hint]);
        }
    }

    [Fact]
    public async Task Search_and_fetch_have_the_shapes_ChatGPT_requires()
    {
        using var server = new McpTestServer();
        server.Write("src/Order total.vb", "Public Class Order\nEnd Class\n");

        var found = await server.RequestAsync("tools/call",
            new JsonObject { ["name"] = "search", ["arguments"] = new JsonObject { ["query"] = "order" } });
        var match = found["result"]!["structuredContent"]!["results"]![0]!;

        Assert.Equal("src/Order total.vb", match["id"]!.GetValue<string>());
        Assert.Equal("basalt://file/src/Order%20total.vb", match["url"]!.GetValue<string>());

        // The text repeats the structure for clients that only read text.
        Assert.True(JsonNode.DeepEquals(
            found["result"]!["structuredContent"],
            JsonNode.Parse(found["result"]!["content"]![0]!["text"]!.GetValue<string>())));

        var fetched = await server.RequestAsync("tools/call",
            new JsonObject { ["name"] = "fetch", ["arguments"] = new JsonObject { ["id"] = match["id"]!.DeepClone() } });
        var document = fetched["result"]!["structuredContent"]!;

        Assert.Equal("Public Class Order\nEnd Class\n", document["text"]!.GetValue<string>());
        Assert.Equal(["id", "metadata", "text", "title", "url"], document.AsObject().Select(p => p.Key).Order());
    }

    [Fact]
    public async Task Stdio_writes_one_message_per_line_and_answers_no_notification()
    {
        using var server = new McpTestServer();
        server.Write("perché.vb", "' riga uno\n' riga due\n");

        var input = string.Join('\n',
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            "{broken",
            """{"jsonrpc":"2.0","id":"a","method":"ping"}""",
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"fetch","arguments":{"id":"perché.vb"}}}""",
            "");

        var lines = await RunAsync(server, input, expectedLines: 3);

        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, line => line["error"]?["code"]?.GetValue<int>() == McpProtocol.ParseError);
        Assert.Contains(lines, line => line["id"]?.ToJsonString() == "\"a\"" && line["result"] is JsonObject);
        Assert.Contains(lines, line => line["id"]?.ToJsonString() == "7"
            && line["result"]!["structuredContent"]!["text"]!.GetValue<string>().Contains("riga due"));
    }

    /// <summary>
    /// Runs the transport over an input that stays open until every answer has
    /// come, because closing it stops the requests still running.
    /// </summary>
    private static async Task<IReadOnlyList<JsonNode>> RunAsync(McpTestServer server, string input, int expectedLines)
    {
        var toServer = new System.IO.Pipelines.Pipe();
        var fromServer = new System.IO.Pipelines.Pipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var running = new StdioTransport(server.Dispatcher, _ => { })
            .RunAsync(toServer.Reader.AsStream(), fromServer.Writer.AsStream(), timeout.Token);

        await toServer.Writer.WriteAsync(Encoding.UTF8.GetBytes(input), timeout.Token);

        using var reader = new StreamReader(fromServer.Reader.AsStream());
        var lines = new List<JsonNode>();

        while (lines.Count < expectedLines) lines.Add(JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!)!);

        await toServer.Writer.CompleteAsync();
        await running;

        // Anything beyond the expected answers, such as a reply to the notification.
        while (await reader.ReadLineAsync(timeout.Token) is { } extra) lines.Add(JsonNode.Parse(extra)!);

        return lines;
    }
}
