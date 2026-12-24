using System.Text;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>What the workspace is and which solution of it is open.</summary>
internal sealed class WorkspaceTools(WorkspaceSession session, McpPermissions granted)
{
    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("workspace_info", "Describe the workspace",
            "Describe the workspace: root folder, open solution, projects, Git branch, permissions and load warnings. "
          + "Fast; it does not load the solution.",
            Schema.Empty(),
            async (_, _, ct) => new McpToolResult(await DescribeAsync(session, granted, ct).ConfigureAwait(false)));

        // Inside the IDE the user chooses the solution.
        if (session.Editor is not null) yield break;

        yield return new McpTool("open_solution", "Open a solution",
            "Load a solution or project for the code tools. Needed only when the workspace has several, to switch, "
          + "or to force a reload; edits and restores are picked up without it.",
            Schema.Object([("path", Schema.Text(".sln, .slnx, .vbproj or .csproj, relative to the root."))], "path"),
            OpenAsync)
        {
            IsIdempotent = true
        };
    }

    public static async Task<string> DescribeAsync(
        WorkspaceSession session, McpPermissions granted, CancellationToken ct)
    {
        var text = new StringBuilder();
        var folderName = Path.GetFileName(session.RootDirectory);

        text.Append("Workspace: ").Append(folderName).Append('\n');
        text.Append("Permissions: read");
        if (granted != McpPermissions.None) text.Append(", ").Append(granted.ToString().ToLowerInvariant());
        text.Append('\n');

        var branch = await session.Git.GetCurrentBranchAsync(ct).ConfigureAwait(false);
        if (branch is not null) text.Append("Git branch: ").Append(branch).Append('\n');

        text.Append("Solution: ")
            .Append(session.SolutionPath is { } solution ? session.Sandbox.Relative(solution) : "not chosen yet")
            .Append(session.IsLoaded ? " (loaded)" : " (loads on first use)")
            .Append('\n');

        var openable = session.FindOpenable();
        text.Append("Solutions and projects:\n");
        foreach (var path in openable.Take(100)) text.Append("- ").Append(session.Sandbox.Relative(path)).Append('\n');
        if (openable.Count == 0) text.Append("(none)\n");

        AppendWarnings(session, text);
        return text.ToString();
    }

    private async Task<McpToolResult> OpenAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        progress.Report("Loading the solution");
        await session.OpenAsync(arguments.Text("path"), ct).ConfigureAwait(false);

        var projects = session.Roslyn.CurrentSolution?.Projects.ToList() ?? [];
        var text = new StringBuilder($"Opened {session.Sandbox.Relative(session.SolutionPath!)}: {projects.Count} project(s).\n");

        foreach (var project in projects)
            text.Append($"- {project.Name} ({project.Language}, {project.DocumentIds.Count} files)\n");

        AppendWarnings(session, text);
        return new McpToolResult(text.ToString());
    }

    private static void AppendWarnings(WorkspaceSession session, StringBuilder text)
    {
        if (!session.IsLoaded || session.Roslyn.LoadWarnings.Count == 0) return;

        text.Append("Load warnings (a restore often solves them):\n");
        foreach (var warning in session.Roslyn.LoadWarnings.Take(20))
            text.Append("- ").Append(AiText.Truncate(warning, 400, "…")).Append('\n');
    }
}
