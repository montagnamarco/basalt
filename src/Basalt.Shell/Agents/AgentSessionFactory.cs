using Basalt.Workspace.Ai.Agents;

namespace Basalt.Shell.Agents;

/// <summary>Builds the session that talks to an agent from the panel, whichever protocol the agent speaks.</summary>
internal static class AgentSessionFactory
{
    /// <summary>The Basalt tools folder: where the IDE keeps what it installs, and the configuration Claude gets.</summary>
    public static string DefaultDataFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".basalt", "agents");

    /// <summary>
    /// A session for <paramref name="kind"/>. Claude's program starts with its first prompt; the others start now.
    /// </summary>
    /// <param name="programPath">What <see cref="AgentProgram.Find(AgentKind, string?)"/> found.</param>
    /// <param name="folder">The solution's folder, which is the agent's working directory.</param>
    /// <param name="apiKey">Claude needs it; Gemini uses it as its own key when it has one; the others sign in with their own programs.</param>
    /// <param name="resumeId">The session id an earlier session reported; the agent may start afresh when it no longer has it.</param>
    /// <param name="dataFolder">Where the IDE keeps agent state; <see cref="DefaultDataFolder"/> when null.</param>
    /// <param name="readTextFile">How an ACP agent reads a file through the IDE, so it sees unsaved text.</param>
    public static IAgentSession Create(
        AgentKind kind,
        string programPath,
        AgentConnection connection,
        string folder,
        string? apiKey,
        string? model,
        string? resumeId,
        string? dataFolder = null,
        AgentFileReader? readTextFile = null)
    {
        var endpoint = new AgentMcpEndpoint(connection.Url, connection.Token);
        var data = dataFolder ?? DefaultDataFolder();

        return kind switch
        {
            AgentKind.ClaudeCode => CreateClaude(programPath, endpoint, connection, folder, apiKey, model, resumeId, data),
            AgentKind.Codex => CreateCodex(programPath, connection, folder, model, resumeId),
            AgentKind.Copilot => CreateAcp(kind, programPath, ["--acp", "--stdio"], endpoint, folder, null, resumeId, readTextFile),
            AgentKind.Gemini => CreateGemini(programPath, endpoint, folder, apiKey, resumeId, readTextFile),
            _ => throw new NotSupportedException($"{AgentProgram.NameOf(kind)} runs in the terminal only.")
        };
    }

    private static IAgentSession CreateClaude(
        string programPath, AgentMcpEndpoint endpoint, AgentConnection connection,
        string folder, string? apiKey, string? model, string? resumeId, string data)
    {
        var options = new ClaudeSessionOptions(
            folder, apiKey ?? "", Path.Combine(data, "claude-config"), endpoint,
            connection.SelfApprovingTools, model, resumeId);

        return new ClaudeAgentSession(programPath, launch => ProcessAgentTransport.Start(launch), options);
    }

    private static IAgentSession CreateCodex(
        string programPath, AgentConnection connection, string folder, string? model, string? resumeId)
    {
        // `--sandbox` is a flag of `codex`, not of `codex app-server`: the session asks for it when it opens the thread.
        IReadOnlyList<string> arguments = ["app-server", .. AgentProgram.CodexServerOverrides(connection)];
        var launch = new AgentLaunch(programPath, arguments, folder, AgentProgram.EnvironmentOf(connection));

        return new CodexAppServerSession(
            ProcessAgentTransport.Start(launch), new CodexSessionOptions(folder, model, resumeId));
    }

    private static IAgentSession CreateGemini(
        string programPath, AgentMcpEndpoint endpoint, string folder, string? apiKey, string? resumeId, AgentFileReader? readTextFile)
    {
        var environment = new Dictionary<string, string>();
        var hasKey = !string.IsNullOrWhiteSpace(apiKey);
        if (hasKey) environment["GEMINI_API_KEY"] = apiKey!;

        return CreateAcp(
            AgentKind.Gemini, programPath, ["--acp"], endpoint, folder, hasKey ? "gemini-api-key" : null, resumeId, readTextFile, environment);
    }

    private static IAgentSession CreateAcp(
        AgentKind kind,
        string programPath,
        IReadOnlyList<string> arguments,
        AgentMcpEndpoint endpoint,
        string folder,
        string? automaticAuthMethod,
        string? resumeId,
        AgentFileReader? readTextFile,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var launch = new AgentLaunch(programPath, arguments, folder, environment ?? new Dictionary<string, string>());
        var options = new AcpSessionOptions(
            AgentProgram.NameOf(kind), folder, endpoint, resumeId, readTextFile, automaticAuthMethod);

        return new AcpSession(ProcessAgentTransport.Start(launch), options);
    }
}
