using System.Runtime.InteropServices;
using System.Text.Json;

namespace Basalt.Shell.Agents;

/// <summary>The agents the IDE can start.</summary>
internal enum AgentKind { ClaudeCode, Codex }

/// <summary>Where an agent's server is and what it may call without asking.</summary>
internal sealed record AgentConnection(string Url, string Token, IReadOnlyList<string> SelfApprovingTools);

/// <summary>
/// The vendors' own command lines: where they are and how they are started.
///
/// Signing in is theirs too. Each opens the browser on its vendor's OAuth page
/// and keeps the tokens itself; the IDE neither sees nor stores them.
/// </summary>
internal static class AgentProgram
{
    /// <summary>Carries the server's token to the agent, out of its command line, which other programs can read.</summary>
    public const string TokenVariable = "BASALT_AGENT_TOKEN";

    /// <summary>A review waits for the user, who may be at lunch.</summary>
    private const int ToolTimeoutSeconds = 24 * 60 * 60;

    private const string Guidance =
        "You are running inside the Basalt IDE, connected to it by the 'basalt' MCP server. "
      + "Change files only with its tools (apply_edits, rename_symbol, apply_code_action and the like): the user sees "
      + "each change before and after in the IDE and accepts or rejects it. Prefer its tools for reading too: they "
      + "see unsaved text and the Visual Basic compiler's own answers. "
      + "Use get_editor_context when the user speaks of 'this' or 'the selection'.";

    public static string NameOf(AgentKind kind) => kind == AgentKind.ClaudeCode ? "Claude Code" : "Codex";

    public static IReadOnlyList<string> SignInArguments(AgentKind kind) =>
        kind == AgentKind.ClaudeCode ? ["auth", "login"] : ["login"];

    public static IReadOnlyList<string> Arguments(AgentKind kind, AgentConnection connection) =>
        kind == AgentKind.ClaudeCode ? ClaudeArguments(connection) : CodexArguments(connection);

    public static IReadOnlyDictionary<string, string> EnvironmentOf(AgentConnection connection) =>
        new Dictionary<string, string>
        {
            [TokenVariable] = connection.Token,

            // Claude Code's own limit on a tool call, in milliseconds.
            ["MCP_TOOL_TIMEOUT"] = $"{ToolTimeoutSeconds * 1000L}"
        };

    private static IReadOnlyList<string> ClaudeArguments(AgentConnection connection)
    {
        var configuration = JsonSerializer.Serialize(new
        {
            mcpServers = new
            {
                basalt = new
                {
                    type = "http",
                    url = connection.Url,
                    headers = new { Authorization = $"Bearer ${{{TokenVariable}}}" }
                }
            }
        });

        return
        [
            "--mcp-config", configuration,
            "--allowedTools", string.Join(',', connection.SelfApprovingTools.Select(tool => $"mcp__basalt__{tool}")),

            // Its own editing tools would write past the review.
            "--disallowedTools", "Edit,Write,NotebookEdit",
            "--append-system-prompt", Guidance
        ];
    }

    private static IReadOnlyList<string> CodexArguments(AgentConnection connection) =>
    [
        // Read only for its own tools: what it changes goes through the IDE.
        "--sandbox", "read-only",
        "-c", $"mcp_servers.basalt.url=\"{connection.Url}\"",
        "-c", $"mcp_servers.basalt.bearer_token_env_var=\"{TokenVariable}\"",
        "-c", $"mcp_servers.basalt.tool_timeout_sec={ToolTimeoutSeconds}",
        "-c", $"developer_instructions=\"{Guidance}\""
    ];

    /// <summary>The installed program: on the path, where its installer puts it, or in the VS Code extension.</summary>
    public static string? Find(AgentKind kind) =>
        Find(kind, Environment.GetEnvironmentVariable("PATH") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string? Find(AgentKind kind, string searchPath, string home)
    {
        var name = kind == AgentKind.ClaudeCode ? "claude" : "codex";
        if (OperatingSystem.IsWindows()) name += ".exe";

        // An IDE started from the Dock or a menu does not have the shell's path.
        string[] usual =
        [
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".claude", "local"),
            "/opt/homebrew/bin",
            "/usr/local/bin"
        ];

        return searchPath
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .Concat(usual)
            .Select(folder => Path.Combine(folder, name))
            .Concat(InExtensions(kind, name, home))
            .FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> InExtensions(AgentKind kind, string name, string home)
    {
        var prefix = kind == AgentKind.ClaudeCode ? "anthropic.claude-code-" : "openai.chatgpt-";

        return new[] { ".vscode", ".vscode-insiders", ".cursor" }
            .Select(editor => Path.Combine(home, editor, "extensions"))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateDirectories(folder, prefix + "*"))
            .OrderByDescending(folder => VersionOf(Path.GetFileName(folder)[prefix.Length..]))
            .SelectMany(folder => kind == AgentKind.ClaudeCode
                ? [Path.Combine(folder, "resources", "native-binary", name)]
                : InPlatformFolders(Path.Combine(folder, "bin"), name));
    }

    /// <summary>The extension may carry several platforms; this machine's own architecture comes first.</summary>
    private static IEnumerable<string> InPlatformFolders(string folder, string name)
    {
        if (!Directory.Exists(folder)) return [];

        var architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";

        return Directory.EnumerateDirectories(folder)
            .Where(platform => Path.GetFileName(platform).Contains(architecture, StringComparison.Ordinal))
            .Select(platform => Path.Combine(platform, name));
    }

    /// <summary>"2.1.358-darwin-arm64" is version 2.1.358; by name, 2.1.99 would come after it.</summary>
    private static Version VersionOf(string text) =>
        Version.TryParse(text.Split('-')[0], out var version) ? version : new Version(0, 0);
}
