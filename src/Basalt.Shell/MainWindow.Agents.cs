using Basalt.Core.Commands;
using Basalt.Core.Localization;
using Basalt.Mcp;
using Basalt.Mcp.Workspace;
using Basalt.Shell.Agents;
using Basalt.Shell.Controls;

namespace Basalt.Shell;

/// <summary>
/// Claude Code and Codex in a terminal of the IDE, connected to the open
/// solution by a server that lives as long as the window. After a change of
/// solution it refuses its agents, saying why, until one is started again.
/// </summary>
public partial class MainWindow
{
    private EmbeddedMcpServer? _agentServer;
    private string? _agentSolution;

    private IReadOnlyList<MenuEntry> AgentMenuEntries() =>
    [
        MenuEntry.Separator,
        new(Localizer.Get(StringKeys.MenuToolsClaudeCode), Action: () => StartAgent(AgentKind.ClaudeCode),
            Gesture: Shortcut(IdeCommands.ToolsClaudeCode)) { Icon = IconKind.Assistant },
        new(Localizer.Get(StringKeys.MenuToolsCodex), Action: () => StartAgent(AgentKind.Codex),
            Gesture: Shortcut(IdeCommands.ToolsCodex)) { Icon = IconKind.Assistant },
        new(Localizer.Get(StringKeys.MenuToolsClaudeSignIn), Action: () => SignIn(AgentKind.ClaudeCode)),
        new(Localizer.Get(StringKeys.MenuToolsCodexSignIn), Action: () => SignIn(AgentKind.Codex))
    ];

    private void StartAgent(AgentKind kind) =>
        Guarded.Run(() => StartAgentAsync(kind), ViewModel.WriteOutput, "agent");

    private void SignIn(AgentKind kind) =>
        Guarded.Run(() => SignInAsync(kind), ViewModel.WriteOutput, "agent");

    private async Task StartAgentAsync(AgentKind kind)
    {
        if (ViewModel.SolutionPath is not { Length: > 0 } solutionPath)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusOpenProjectFirst);
            return;
        }

        if (await FindAgentAsync(kind) is not { } program) return;

        var server = await AgentServerForAsync(solutionPath);
        var connection = new AgentConnection(server.Url, server.Token, server.SelfApprovingTools);

        await StartProgramInTerminalAsync(
            AgentProgram.NameOf(kind), program, AgentProgram.Arguments(kind, connection),
            FolderOf(solutionPath), AgentProgram.EnvironmentOf(connection));

        _assistant?.AppendNotice(Localizer.Get(StringKeys.AgentConnected, AgentProgram.NameOf(kind)));
    }

    private async Task SignInAsync(AgentKind kind)
    {
        if (await FindAgentAsync(kind) is not { } program) return;

        var folder = ViewModel.SolutionPath is { Length: > 0 } solutionPath
            ? FolderOf(solutionPath)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        await StartProgramInTerminalAsync(
            Localizer.Get(StringKeys.AgentSignInTitle, AgentProgram.NameOf(kind)),
            program, AgentProgram.SignInArguments(kind), folder, environment: null);
    }

    private async Task<string?> FindAgentAsync(AgentKind kind)
    {
        var program = await Task.Run(() => AgentProgram.Find(kind));

        if (program is null)
            ViewModel.StatusMessage = Localizer.Get(StringKeys.AgentNotFound, AgentProgram.NameOf(kind));

        return program;
    }

    /// <summary>One server for every agent on the same solution; another solution gets its own.</summary>
    private async Task<EmbeddedMcpServer> AgentServerForAsync(string solutionPath)
    {
        if (_agentServer is { } running && _agentSolution == solutionPath) return running;

        StopAgentServer();

        var editor = new McpEditorHost(
            ViewModel, _assistant!, solutionPath, CurrentEditor, OpenAtAsync, () => ShowTool(_factory.Assistant));

        var services = ViewModel.ShareWithAgents(editor, solutionPath);
        var started = await Task.Run(() => EmbeddedMcpServer.StartAsync(services, ViewModel.WriteOutput));

        // Two agents started together would each have found no server.
        if (_agentServer is { } first && _agentSolution == solutionPath)
        {
            await started.DisposeAsync();
            return first;
        }

        _agentServer = started;
        _agentSolution = solutionPath;
        return started;
    }

    private void StopAgentServer()
    {
        if (_agentServer is not { } server) return;

        _agentServer = null;
        _agentSolution = null;

        // Off the interface thread, which the calls being ended may be waiting for.
        _ = Task.Run(async () => await server.DisposeAsync());
    }

    private static string FolderOf(string solutionPath)
    {
        var full = Path.GetFullPath(solutionPath);
        return Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
    }

    private void ShowBeforeAfter(AiCompareRequest request) =>
        new BeforeAfterWindow(request, decision => _assistant?.Decide(decision)).Show(this);
}
