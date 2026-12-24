using Basalt.Mcp.Workspace;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// What an agent's server works with: the services this window already
    /// uses, so the agent and the user get the same answers from one compiler.
    /// </summary>
    internal EditorServices ShareWithAgents(IEditorHost editor, string solutionPath) =>
        new(editor, solutionPath, _languageService, Languages, Compatibility, BuildGate);
}
