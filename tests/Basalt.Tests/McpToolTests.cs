using System.Text;
using System.Text.Json.Nodes;
using Basalt.Mcp;

namespace Basalt.Tests;

/// <summary>What the tools may touch, and what they leave alone.</summary>
public class McpToolTests
{
    [Fact]
    public async Task A_read_only_server_neither_lists_nor_runs_the_other_tools()
    {
        using var server = new McpTestServer();
        server.Write("a.vb", "old");

        var tools = (await server.RequestAsync("tools/list"))["result"]!["tools"]!.AsArray();

        Assert.All(tools, tool => Assert.True(tool!["annotations"]!["readOnlyHint"]!.GetValue<bool>()));

        foreach (var name in new[] { "apply_edits", "build", "git_push", "db_query" })
        {
            var body = await server.RequestAsync("tools/call", new JsonObject { ["name"] = name });
            Assert.Contains("--allow", body["error"]!["message"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task A_refactoring_that_can_write_does_not_call_itself_read_only()
    {
        using var server = new McpTestServer(McpPermissions.Write);

        var tools = (await server.RequestAsync("tools/list"))["result"]!["tools"]!.AsArray();
        var rename = tools.Single(tool => tool!["name"]!.GetValue<string>() == "rename_symbol")!;

        Assert.False(rename["annotations"]!["readOnlyHint"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("read_file", "path", "../outside.txt")]
    [InlineData("read_file", "path", ".env")]
    [InlineData("fetch", "id", ".env")]
    [InlineData("delete_file", "path", ".git/config")]
    [InlineData("db_schema", "path", "/etc/hosts")]
    public async Task Paths_outside_the_root_and_secrets_are_refused(string tool, string argument, string path)
    {
        using var server = new McpTestServer(McpPermissions.All);
        server.Write(".env", "SECRET=1");
        server.Write(".git/config", "x");

        var (text, isError) = await server.CallAsync(tool, new JsonObject { [argument] = path });

        Assert.True(isError);
        Assert.DoesNotContain("SECRET", text);
        Assert.True(File.Exists(Path.Combine(server.Root, ".git/config")));
    }

    [Fact]
    public async Task A_secret_read_as_a_resource_looks_like_a_missing_one()
    {
        using var server = new McpTestServer();
        server.Write(".env", "SECRET=1");

        var secret = await server.RequestAsync("resources/read", new JsonObject { ["uri"] = "basalt://file/.env" });
        var missing = await server.RequestAsync("resources/read", new JsonObject { ["uri"] = "basalt://file/none.vb" });

        Assert.Equal(missing["error"]!["message"]!.ToJsonString(), secret["error"]!["message"]!.ToJsonString());
    }

    [Fact]
    public async Task A_misspelled_argument_is_reported_instead_of_ignored()
    {
        using var server = new McpTestServer();

        var (text, isError) = await server.CallAsync("list_files", new JsonObject { ["pattern"] = "*.vb" });

        Assert.True(isError);
        Assert.Contains("pattern", text);
        Assert.Contains("glob", text);
    }

    [Fact]
    public async Task Preview_shows_the_diff_and_apply_writes_it_twice_in_a_row()
    {
        using var server = new McpTestServer(McpPermissions.Write);
        server.Write("a.vb", "one\r\ntwo\r\n");
        await server.CallAsync("read_file", new JsonObject { ["path"] = "a.vb" });

        var (preview, _) = await server.CallAsync("preview_edits", Edit("a.vb", "one", "1"));

        Assert.Contains("+1", preview);
        Assert.Equal("one\r\ntwo\r\n", server.Read("a.vb"));

        await server.CallAsync("apply_edits", Edit("a.vb", "one", "1"));
        var (text, isError) = await server.CallAsync("apply_edits", Edit("a.vb", "two", "2"));

        Assert.False(isError, text);
        Assert.Equal("1\r\n2\r\n", server.Read("a.vb"));
    }

    [Fact]
    public async Task An_edit_keeps_the_byte_order_mark_and_refuses_an_encoding_it_would_destroy()
    {
        using var server = new McpTestServer(McpPermissions.Write);
        var marked = server.Write("marked.vb", "");
        File.WriteAllText(marked, "one", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var legacy = server.Write("legacy.vb", "");
        byte[] legacyBytes = [.. "one perch"u8, 0xE9];
        File.WriteAllBytes(legacy, legacyBytes);

        await server.CallAsync("apply_edits", Edit("marked.vb", "one", "two"));
        var (_, isError) = await server.CallAsync("apply_edits", Edit("legacy.vb", "one", "two"));

        Assert.Equal([0xEF, 0xBB, 0xBF, .. "two"u8], File.ReadAllBytes(marked));
        Assert.True(isError);
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacy));
    }

    [Fact]
    public async Task A_file_edited_behind_the_server_is_seen_by_the_next_question()
    {
        using var server = new McpTestServer(McpPermissions.Write);
        server.Write("App.vbproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var path = server.Write("Order.vb", "Public Class Order\nEnd Class\n");

        var (before, _) = await server.CallAsync("find_symbol", new JsonObject { ["name"] = "Order" });
        Assert.Contains("Order.vb:1:14", before);

        File.WriteAllText(path, "Public Class Invoice\n    Public Sub Send()\n    End Sub\nEnd Class\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        server.Write("Added.vb", "Public Class Customer\nEnd Class\n");

        var (changed, _) = await server.CallAsync("find_symbol", new JsonObject { ["name"] = "Invoice" });
        var (added, _) = await server.CallAsync("find_symbol", new JsonObject { ["name"] = "Customer" });

        Assert.Contains("Order.vb:1:14", changed);
        Assert.Contains("Added.vb:1:14", added);

        var (renamed, isError) = await server.CallAsync("rename_symbol", new JsonObject
        {
            ["path"] = "Order.vb", ["line"] = 2, ["symbol"] = "Send", ["new_name"] = "Post", ["apply"] = true
        });

        Assert.False(isError, renamed);
        Assert.Contains("Public Sub Post()", server.Read("Order.vb"));

        server.Write("Caller.vb", "Module Caller\n    Sub Run(invoice As Invoice)\n        invoice.Post()\n    End Sub\nEnd Module\n");
        var (signature, _) = await server.CallAsync("signature_help",
            new JsonObject { ["path"] = "Caller.vb", ["line"] = 3, ["column"] = 22 });

        Assert.Contains("Post()", signature);
    }

    [Fact]
    public async Task Tools_that_run_code_or_overwrite_say_so()
    {
        using var server = new McpTestServer(McpPermissions.All);
        var tools = (await server.RequestAsync("tools/list"))["result"]!["tools"]!.AsArray();

        bool Hint(string tool, string hint) =>
            tools.Single(entry => entry!["name"]!.GetValue<string>() == tool)!["annotations"]![hint]!.GetValue<bool>();

        Assert.All(new[] { "restore", "evaluate_vb", "run_tests", "git_push" }, tool => Assert.True(Hint(tool, "openWorldHint"), tool));
        Assert.All(new[] { "rename_symbol", "apply_edits", "remove_package" }, tool => Assert.True(Hint(tool, "destructiveHint"), tool));
        Assert.False(Hint("read_file", "openWorldHint"));
    }

    [Fact]
    public async Task Git_tools_take_no_options_and_show_no_secrets()
    {
        using var server = new McpTestServer(McpPermissions.Write);
        await Basalt.Workspace.GitSourceControlService.InitializeAsync(server.Root, ct: TestContext.Current.CancellationToken);
        server.Write("new.vb", "Module Fresh\n");
        server.Write("server.pem", "PASSWORD=hunter2\n");

        var (status, _) = await server.CallAsync("git_status", []);
        var (diff, _) = await server.CallAsync("git_diff", []);

        Assert.Contains("new.vb", status);
        Assert.Contains("+Module Fresh", diff);
        Assert.DoesNotContain("server.pem", status);
        Assert.DoesNotContain("hunter2", diff);
        Assert.DoesNotContain(server.Root.TrimStart('/'), diff);

        var target = Path.Combine(server.Root, "written.txt");
        var (_, isError) = await server.CallAsync("git_show", new JsonObject { ["commit"] = $"--output={target}" });

        Assert.True(isError);
        Assert.False(File.Exists(target));
    }

    private static JsonObject Edit(string path, string oldText, string newText) => new()
    {
        ["edits"] = new JsonArray(new JsonObject { ["path"] = path, ["old_text"] = oldText, ["new_text"] = newText })
    };
}
