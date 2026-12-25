using System.Text.Json;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>Where the Basalt MCP server is and the token that opens it.</summary>
internal sealed record AgentMcpEndpoint(string Url, string Token);

/// <summary>
/// What every agent is told about the IDE, kept in one place so the terminal
/// and the panel give the same instructions.
/// </summary>
internal static class AgentInstructions
{
    /// <summary>Carries the server's token to the agent, out of its command line, which other programs can read.</summary>
    public const string TokenVariable = "BASALT_AGENT_TOKEN";

    /// <summary>A review waits for the user, who may be at lunch.</summary>
    public const int ToolTimeoutSeconds = 24 * 60 * 60;

    public const string ServerName = "basalt";

    public const string Guidance =
        "You are running inside the Basalt IDE, connected to it by the 'basalt' MCP server. "
      + "Change files only with its tools (apply_edits, rename_symbol, apply_code_action and the like): the user sees "
      + "each change before and after in the IDE and accepts or rejects it. Prefer its tools for reading too: they "
      + "see unsaved text and the Visual Basic compiler's own answers. "
      + "Use get_editor_context when the user speaks of 'this' or 'the selection'.";

    /// <summary>The server as Claude Code's <c>--mcp-config</c> and Copilot's <c>--additional-mcp-config</c> read it; the token stays in the environment.</summary>
    public static string McpConfigurationJson(string url, bool withToolFilter)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer ${{{TokenVariable}}}" };
        var server = new Dictionary<string, object>
        {
            ["type"] = "http",
            ["url"] = url,
            ["headers"] = headers
        };

        if (withToolFilter) server["tools"] = new[] { "*" };

        return JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object> { [ServerName] = server } });
    }
}
