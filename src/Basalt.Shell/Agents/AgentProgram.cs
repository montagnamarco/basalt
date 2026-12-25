using System.Runtime.InteropServices;
using System.Text.Json;
using Basalt.Core.Localization;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Shell.Agents;

/// <summary>The agents the IDE can start.</summary>
internal enum AgentKind { ClaudeCode, Codex, Copilot, Gemini, Antigravity }

/// <summary>Where an agent's server is and what it may call without asking.</summary>
internal sealed record AgentConnection(string Url, string Token, IReadOnlyList<string> SelfApprovingTools);

/// <summary>
/// How one agent is started in the terminal: arguments, environment, and a
/// note for the user when the agent cannot be given the Basalt tools.
/// </summary>
internal sealed record AgentTerminalLaunch(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string? McpNotice);

/// <summary>Everything the IDE knows about one agent's command line.</summary>
/// <param name="Command">The program's name without extension.</param>
/// <param name="ExtensionPrefix">The VS Code extension that carries the program, or null.</param>
/// <param name="InstallUrl">The vendor's own page on how to install it.</param>
/// <param name="SignInArguments">Arguments that make the program sign the user in; empty when it does that by itself.</param>
/// <param name="HasPanelSession">Whether the panel can talk to it, or only the terminal.</param>
internal sealed record AgentDescriptor(
    AgentKind Kind,
    string Name,
    string Command,
    string? ExtensionPrefix,
    string InstallUrl,
    IReadOnlyList<string> SignInArguments,
    bool HasPanelSession);

/// <summary>
/// The vendors' own command lines: where they are and how they are started.
///
/// Signing in is theirs too. Each opens the browser on its vendor's OAuth page
/// and keeps the tokens itself; the IDE neither sees nor stores them.
/// </summary>
internal static class AgentProgram
{
    /// <summary>Carries the server's token to the agent, out of its command line, which other programs can read.</summary>
    public const string TokenVariable = AgentInstructions.TokenVariable;

    private static readonly IReadOnlyDictionary<AgentKind, AgentDescriptor> Descriptors =
        new Dictionary<AgentKind, AgentDescriptor>
        {
            [AgentKind.ClaudeCode] = new(
                AgentKind.ClaudeCode, "Claude", "claude", "anthropic.claude-code-",
                "https://code.claude.com/docs/en/overview", [], HasPanelSession: true),

            [AgentKind.Codex] = new(
                AgentKind.Codex, "ChatGPT (Codex)", "codex", "openai.chatgpt-",
                "https://developers.openai.com/codex/cli", ["login"], HasPanelSession: true),

            [AgentKind.Copilot] = new(
                AgentKind.Copilot, "GitHub Copilot", "copilot", null,
                "https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/install-copilot-cli",
                ["login"], HasPanelSession: true),

            [AgentKind.Gemini] = new(
                AgentKind.Gemini, "Gemini", "gemini", null,
                "https://geminicli.com/docs/get-started/installation/", [], HasPanelSession: true),

            [AgentKind.Antigravity] = new(
                AgentKind.Antigravity, "Antigravity", "agy", null,
                "https://antigravity.google/docs/cli", [], HasPanelSession: false)
        };

    public static AgentDescriptor DescriptorOf(AgentKind kind) => Descriptors[kind];

    public static string NameOf(AgentKind kind) => Descriptors[kind].Name;

    public static string InstallUrl(AgentKind kind) => Descriptors[kind].InstallUrl;

    /// <summary>Claude Code signs in by itself on its first run in the terminal, so it has no sign-in command here.</summary>
    public static IReadOnlyList<string> SignInArguments(AgentKind kind) => Descriptors[kind].SignInArguments;

    public static IReadOnlyList<string> Arguments(AgentKind kind, AgentConnection connection) => kind switch
    {
        AgentKind.ClaudeCode => ClaudeArguments(connection),
        AgentKind.Codex => CodexArguments(connection),
        AgentKind.Copilot => CopilotArguments(connection),
        _ => []
    };

    public static IReadOnlyDictionary<string, string> EnvironmentOf(AgentConnection connection) =>
        new Dictionary<string, string>
        {
            [TokenVariable] = connection.Token,

            // Claude Code's own limit on a tool call, in milliseconds.
            ["MCP_TOOL_TIMEOUT"] = $"{AgentInstructions.ToolTimeoutSeconds * 1000L}"
        };

    /// <summary>
    /// What the terminal starts for an agent.
    ///
    /// Gemini reads its servers from settings files, and its documented way to
    /// add one without touching the user's own files is a system settings file
    /// named by GEMINI_CLI_SYSTEM_SETTINGS_PATH, written into the IDE's own
    /// folder. Antigravity documents only the user's and the workspace's files,
    /// so it starts without the server and the notice says so.
    /// </summary>
    public static AgentTerminalLaunch TerminalLaunch(AgentKind kind, AgentConnection connection, string? supportFolder)
    {
        var environment = new Dictionary<string, string>(EnvironmentOf(connection));

        if (kind == AgentKind.Gemini && supportFolder is not null)
        {
            environment["GEMINI_CLI_SYSTEM_SETTINGS_PATH"] = WriteGeminiSettings(connection, supportFolder);
            return new AgentTerminalLaunch([], environment, McpNotice: null);
        }

        if (kind is AgentKind.Gemini or AgentKind.Antigravity)
        {
            var notice = Localizer.Get(StringKeys.AgentSessionNoMcpFlag, NameOf(kind));
            return new AgentTerminalLaunch([], environment, notice);
        }

        return new AgentTerminalLaunch(Arguments(kind, connection), environment, McpNotice: null);
    }

    private static string WriteGeminiSettings(AgentConnection connection, string supportFolder)
    {
        var folder = Path.Combine(supportFolder, "gemini");
        Directory.CreateDirectory(folder);

        var settings = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [AgentInstructions.ServerName] = new
                {
                    httpUrl = connection.Url,
                    headers = new { Authorization = $"Bearer ${{{TokenVariable}}}" },
                    timeout = AgentInstructions.ToolTimeoutSeconds * 1000L
                }
            }
        };

        var path = Path.Combine(folder, "system-settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(settings));

        return path;
    }

    private static IReadOnlyList<string> ClaudeArguments(AgentConnection connection) =>
    [
        "--mcp-config", AgentInstructions.McpConfigurationJson(connection.Url, withToolFilter: false),
        "--allowedTools", string.Join(',', connection.SelfApprovingTools.Select(tool => $"mcp__basalt__{tool}")),

        // Its own editing tools would write past the review.
        "--disallowedTools", "Edit,Write,NotebookEdit",
        "--append-system-prompt", AgentInstructions.Guidance
    ];

    private static IReadOnlyList<string> CodexArguments(AgentConnection connection) =>
    [
        // Read only for its own tools: what it changes goes through the IDE.
        "--sandbox", "read-only",
        .. CodexServerOverrides(connection)
    ];

    /// <summary>The overrides both `codex` and `codex app-server` accept; `--sandbox` is a flag of the first only.</summary>
    public static IReadOnlyList<string> CodexServerOverrides(AgentConnection connection) =>
    [
        "-c", $"mcp_servers.basalt.url=\"{connection.Url}\"",
        "-c", $"mcp_servers.basalt.bearer_token_env_var=\"{TokenVariable}\"",
        "-c", $"mcp_servers.basalt.tool_timeout_sec={AgentInstructions.ToolTimeoutSeconds}",
        "-c", $"developer_instructions=\"{AgentInstructions.Guidance}\""
    ];

    private static IReadOnlyList<string> CopilotArguments(AgentConnection connection) =>
        ["--additional-mcp-config", AgentInstructions.McpConfigurationJson(connection.Url, withToolFilter: true)];

    /// <summary>The installed program: on the path, where its installer puts it, in the IDE's tools folder or in the VS Code extension.</summary>
    public static string? Find(AgentKind kind, string? toolsFolder = null) =>
        Find(kind, Environment.GetEnvironmentVariable("PATH") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), toolsFolder);

    internal static string? Find(AgentKind kind, string searchPath, string home, string? toolsFolder = null)
    {
        var descriptor = Descriptors[kind];
        var names = FileNames(descriptor.Command);

        // An IDE started from the Dock or a menu does not have the shell's path.
        string[] usual =
        [
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".claude", "local"),
            Path.Combine(home, ".npm-global", "bin"),
            Path.Combine(home, "AppData", "Roaming", "npm"),
            "/opt/homebrew/bin",
            "/usr/local/bin"
        ];

        return InToolsFolder(toolsFolder, descriptor.Command)
            .Concat(searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Where(Path.IsPathFullyQualified))
            .Concat(usual)
            .SelectMany(folder => names.Select(name => Path.Combine(folder, name)))
            .Concat(InExtensions(descriptor, names[0], home))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>On Windows the program is an .exe, or an npm shim: a .cmd, or a .ps1 when npm was run from PowerShell.</summary>
    private static string[] FileNames(string command) =>
        OperatingSystem.IsWindows() ? [$"{command}.exe", $"{command}.cmd", $"{command}.ps1"] : [command];

    private static IEnumerable<string> InToolsFolder(string? toolsFolder, string command)
    {
        if (toolsFolder is null) return [];

        return
        [
            toolsFolder,
            Path.Combine(toolsFolder, command),
            Path.Combine(toolsFolder, command, "bin")
        ];
    }

    private static IEnumerable<string> InExtensions(AgentDescriptor descriptor, string name, string home)
    {
        if (descriptor.ExtensionPrefix is not { } prefix) return [];

        return new[] { ".vscode", ".vscode-insiders", ".cursor" }
            .Select(editor => Path.Combine(home, editor, "extensions"))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateDirectories(folder, prefix + "*"))
            .OrderByDescending(folder => VersionOf(Path.GetFileName(folder)[prefix.Length..]))
            .SelectMany(folder => descriptor.Kind == AgentKind.ClaudeCode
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
