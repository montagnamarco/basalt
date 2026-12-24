using System.Text;
using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Mcp.Workspace;
using Basalt.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.SourceControl;

namespace Basalt.Mcp.Tools;

/// <summary>
/// Git, through the IDE's own service.
///
/// Files outside the workspace root or that may hold secrets are left out even
/// though Git tracks them: a diff would otherwise show what read_file refuses.
/// </summary>
internal sealed class GitTools(WorkspaceSession session)
{
    private const int MaxDiffedFiles = 200;
    private const long MaxUntrackedBytes = 1024 * 1024;
    private const int DefaultCommits = 20;
    private const int MaxCommits = 200;

    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("git_status", "Show Git status",
            "Show the current branch, how it stands to its upstream and the changed files.",
            Schema.Empty(), (_, _, ct) => StatusAsync(ct));

        yield return new McpTool("git_diff", "Show uncommitted changes",
            "Show uncommitted changes as a diff: what is not staged, new files included, or with staged true what is.",
            Schema.Object(
                [Schema.Path("One file; omit for all."), ("staged", Schema.Flag("Show what would be committed."))]),
            DiffAsync);

        yield return new McpTool("git_log", "List commits",
            "List recent commits of all branches, newest first.",
            Schema.Object([("limit", Schema.Integer($"Default {DefaultCommits}, at most {MaxCommits}."))]),
            LogAsync);

        yield return new McpTool("git_show", "Show a commit",
            "Show one commit: author, date, subject and diff.",
            Schema.Object([("commit", Schema.Text("Commit id, or at least its first 4 digits."))], "commit"),
            ShowAsync);

        yield return new McpTool("git_branches", "List branches",
            "List local and remote branches with their upstream.",
            Schema.Empty(), (_, _, ct) => BranchesAsync(ct));

        yield return Change("git_stage", "Stage files", "Stage changed files for the next commit.",
            [Paths()], ["paths"],
            async (arguments, ct) =>
            {
                var paths = await RepositoryPathsAsync(arguments, ct).ConfigureAwait(false);
                await session.Git.StageAsync(paths, ct).ConfigureAwait(false);
                return $"Staged {paths.Count} file(s).";
            });

        yield return Change("git_unstage", "Unstage files", "Take files out of the next commit; their content stays.",
            [Paths()], ["paths"],
            async (arguments, ct) =>
            {
                var paths = await RepositoryPathsAsync(arguments, ct).ConfigureAwait(false);
                await session.Git.UnstageAsync(paths, ct).ConfigureAwait(false);
                return $"Unstaged {paths.Count} file(s).";
            });

        yield return Change("git_discard", "Discard changes",
            "Discard the uncommitted changes of files. They cannot be recovered.",
            [Paths()], ["paths"],
            async (arguments, ct) =>
            {
                var paths = await RepositoryPathsAsync(arguments, ct).ConfigureAwait(false);
                await session.Git.DiscardChangesAsync(paths, ct).ConfigureAwait(false);
                return $"Discarded the changes of {paths.Count} file(s).";
            },
            isDestructive: true);

        yield return Change("git_commit", "Commit", "Commit what is staged.",
            [("message", Schema.Text("Commit message."))], ["message"],
            async (arguments, ct) =>
            {
                await session.Git.CommitAsync(arguments.Text("message"), ct: ct).ConfigureAwait(false);
                return "Committed.";
            });

        yield return Change("git_create_branch", "Create a branch", "Create a branch from the current commit and switch to it.",
            [("name", Schema.Text("Name of the branch."))], ["name"],
            async (arguments, ct) =>
            {
                var name = BranchName(arguments);
                await session.Git.CreateBranchAsync(name, checkout: true, ct).ConfigureAwait(false);
                return $"Created {name} and switched to it.";
            });

        yield return Change("git_checkout", "Switch branch", "Switch to an existing branch.",
            [("name", Schema.Text("Name of the branch."))], ["name"],
            async (arguments, ct) =>
            {
                var name = await ExistingBranchAsync(arguments, ct).ConfigureAwait(false);
                await session.Git.CheckoutAsync(name, ct).ConfigureAwait(false);
                return $"Switched to {name}.";
            });

        yield return Change("git_merge", "Merge a branch", "Merge an existing branch into the current one.",
            [("name", Schema.Text("Name of the branch to merge."))], ["name"],
            async (arguments, ct) =>
            {
                var name = await ExistingBranchAsync(arguments, ct).ConfigureAwait(false);
                await session.Git.MergeAsync(name, ct).ConfigureAwait(false);
                return $"Merged {name}.";
            });

        yield return Remote("git_fetch", "Fetch", "Download the remote's commits without changing any file.",
            session.Git.FetchAsync);

        yield return Remote("git_pull", "Pull", "Download the remote's commits and merge them into the current branch.",
            session.Git.PullAsync);

        yield return Remote("git_push", "Push", "Publish the current branch's commits to its remote.",
            session.Git.PushAsync);
    }

    private static (string, JsonObject) Paths() => ("paths", Schema.Texts("Files, relative to the workspace root."));

    private static McpTool Change(
        string name, string title, string description,
        IEnumerable<(string Name, JsonObject Schema)> properties, string[] required,
        Func<ToolArguments, CancellationToken, Task<string>> run, bool isDestructive = false) =>
        new(name, title, description, Schema.Object(properties, required),
            async (arguments, _, ct) => new McpToolResult(await run(arguments, ct).ConfigureAwait(false)))
        {
            Requires = McpPermissions.Write,
            IsDestructive = isDestructive
        };

    private static McpTool Remote(
        string name, string title, string description, Func<CancellationToken, Task<string>> run) =>
        new(name, title, description, Schema.Empty(), async (_, progress, ct) =>
        {
            progress.Report(title);
            var output = await run(ct).ConfigureAwait(false);
            return new McpToolResult(string.IsNullOrWhiteSpace(output) ? "Done." : output);
        })
        {
            Requires = McpPermissions.Write | McpPermissions.Network
        };

    private async Task<McpToolResult> StatusAsync(CancellationToken ct)
    {
        await RequireRepositoryAsync(ct).ConfigureAwait(false);

        var branch = await session.Git.GetCurrentBranchAsync(ct).ConfigureAwait(false);
        var upstream = await session.Git.GetUpstreamStateAsync(ct).ConfigureAwait(false);
        var files = await VisibleChangesAsync(ct).ConfigureAwait(false);

        var text = new StringBuilder($"Branch: {branch ?? "(detached)"}\n");

        text.Append(upstream.IsUntracked
            ? "No upstream.\n"
            : $"Upstream: {upstream.Upstream}, {upstream.Ahead} ahead, {upstream.Behind} behind.\n");

        if (files.Count == 0) text.Append("No changes.\n");

        foreach (var (change, path) in files)
            text.Append($"{(change.Staged ? "staged  " : "unstaged")} {change.Kind}: {path}\n");

        return new McpToolResult(text.ToString());
    }

    private async Task<McpToolResult> DiffAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        var location = await RequireRepositoryAsync(ct).ConfigureAwait(false);
        var isStaged = arguments.Flag("staged");
        var only = arguments.OptionalText("path") is { } path
            ? session.Sandbox.Relative(session.Sandbox.Resolve(path))
            : null;

        var files = (await VisibleChangesAsync(ct).ConfigureAwait(false))
            .Where(file => file.Change.Staged == isStaged && (only is null || file.Path == only))
            .ToList();

        var text = new StringBuilder();

        foreach (var (change, _) in files.Take(MaxDiffedFiles))
        {
            text.Append(change.Kind == FileChangeKind.Untracked
                ? await UntrackedDiffAsync(location.WorkTree, change.Path, ct).ConfigureAwait(false)
                : await session.Git.GetDiffAsync(change.Path, isStaged, change.OldPath, ct).ConfigureAwait(false));
        }

        if (files.Count > MaxDiffedFiles) text.Append($"({files.Count - MaxDiffedFiles} more files)\n");

        return new McpToolResult(text.Length == 0 ? "No changes." : text.ToString());
    }

    private async Task<string> UntrackedDiffAsync(string workTree, string path, CancellationToken ct)
    {
        var fullPath = Path.Combine(workTree, path);
        var size = new FileInfo(fullPath) is { Exists: true } file ? file.Length : 0;

        // Git would hand over the whole file, which may be a video or a database.
        if (size > MaxUntrackedBytes) return $"New file {path}, {size} bytes, not shown.\n";

        var diff = await session.Git.GetUntrackedDiffAsync(fullPath, ct).ConfigureAwait(false);

        // Its headers name the file by its full path, without the leading slash.
        return diff.Replace(workTree.Replace('\\', '/').TrimStart('/') + "/", "");
    }

    private async Task<McpToolResult> LogAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        await RequireRepositoryAsync(ct).ConfigureAwait(false);

        var limit = Math.Clamp(arguments.OptionalInteger("limit") ?? DefaultCommits, 1, MaxCommits);
        var text = new StringBuilder();

        await foreach (var batch in session.History.ReadAsync(limit, limit, ct).ConfigureAwait(false))
        {
            foreach (var commit in batch.Take(limit)) text.Append(Describe(commit)).Append('\n');
            break;
        }

        return new McpToolResult(text.Length == 0 ? "There are no commits." : text.ToString());
    }

    private async Task<McpToolResult> ShowAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        var location = await RequireRepositoryAsync(ct).ConfigureAwait(false);
        var commit = await FindCommitAsync(arguments.Text("commit"), ct).ConfigureAwait(false);
        var files = await session.History.GetFilesAsync(commit, ct).ConfigureAwait(false);

        var visible = files.Where(file => IsVisible(location, file.Path, file.OldPath)).ToList();
        var text = new StringBuilder(Describe(commit)).Append("\n\n");

        foreach (var file in visible.Take(MaxDiffedFiles))
            text.Append(await session.History.GetFileDiffAsync(commit, file, ct).ConfigureAwait(false)).Append('\n');

        if (visible.Count > MaxDiffedFiles) text.Append($"({visible.Count - MaxDiffedFiles} more files)\n");

        return new McpToolResult(text.ToString());
    }

    private async Task<McpToolResult> BranchesAsync(CancellationToken ct)
    {
        await RequireRepositoryAsync(ct).ConfigureAwait(false);
        var branches = await session.Git.GetBranchesAsync(ct).ConfigureAwait(false);

        return new McpToolResult(branches.Count == 0
            ? "There are no branches yet."
            : string.Join('\n', branches.Select(branch =>
                $"{(branch.IsCurrent ? "* " : "  ")}{branch.Name}{(branch.IsRemote ? " (remote)" : "")}"
              + (branch.Upstream is null ? "" : $" -> {branch.Upstream}, {branch.Ahead} ahead, {branch.Behind} behind"))));
    }

    private static string Describe(HistoryCommit commit)
    {
        var names = commit.Refs.Count == 0 ? "" : $" ({string.Join(", ", commit.Refs.Select(reference => reference.Name))})";
        return $"{commit.ShortSha} {commit.When:yyyy-MM-dd HH:mm} {commit.Author}: {commit.Subject}{names}";
    }

    /// <summary>
    /// A commit by the start of its id, looked up in the history. The text
    /// given never reaches Git's command line, where it could be an option.
    /// </summary>
    private async Task<HistoryCommit> FindCommitAsync(string id, CancellationToken ct)
    {
        if (id.Length < 4 || !id.All(char.IsAsciiHexDigit))
            throw new AiToolException("Give at least the first 4 digits of the commit's id.");

        await foreach (var batch in session.History.ReadAsync(200, 2000, ct).ConfigureAwait(false))
        {
            if (batch.FirstOrDefault(commit => commit.Sha.StartsWith(id, StringComparison.OrdinalIgnoreCase)) is { } found)
                return found;
        }

        throw new AiToolException($"No commit starts with '{id}'.");
    }

    private async Task<RepositoryLocation> RequireRepositoryAsync(CancellationToken ct) =>
        await session.Git.GetRepositoryLocationAsync(ct).ConfigureAwait(false)
        ?? throw new AiToolException("The workspace is not in a Git repository.");

    /// <summary>The changes a caller may see, each with its path relative to the workspace root.</summary>
    private async Task<IReadOnlyList<(FileChange Change, string Path)>> VisibleChangesAsync(CancellationToken ct)
    {
        var location = await RequireRepositoryAsync(ct).ConfigureAwait(false);
        var changes = await session.Git.GetStatusAsync(ct).ConfigureAwait(false);

        return [.. changes
            .Where(change => IsVisible(location, change.Path, change.OldPath))
            .Select(change => (change, RelativeToRoot(location, change.Path)))];
    }

    private bool IsVisible(RepositoryLocation location, string path, string? oldPath) =>
        session.IsVisible(Path.Combine(location.WorkTree, path))
        && (string.IsNullOrEmpty(oldPath) || session.IsVisible(Path.Combine(location.WorkTree, oldPath)));

    private string RelativeToRoot(RepositoryLocation location, string repositoryPath) =>
        session.Sandbox.Relative(session.Sandbox.Resolve(Path.Combine(location.WorkTree, repositoryPath)));

    /// <summary>
    /// Changed files as Git names them, from paths relative to the root. Only
    /// files Git reports as changed: a folder or a pattern would take in more
    /// than the caller, and whoever approves the call, can see.
    /// </summary>
    private async Task<IReadOnlyList<string>> RepositoryPathsAsync(ToolArguments arguments, CancellationToken ct)
    {
        var changes = await VisibleChangesAsync(ct).ConfigureAwait(false);
        var paths = new List<string>();

        foreach (var path in arguments.Texts("paths"))
        {
            var relative = session.Sandbox.Relative(session.Sandbox.ResolveForWrite(path));
            var change = changes.FirstOrDefault(candidate => candidate.Path == relative).Change
                ?? throw new AiToolException($"'{path}' has no uncommitted change.");

            paths.Add(change.Path);
        }

        return paths.Count > 0 ? paths : throw new AiToolException("Name at least one file.");
    }

    private static string BranchName(ToolArguments arguments)
    {
        var name = arguments.Text("name");

        return name.StartsWith('-') || name.Any(char.IsWhiteSpace)
            ? throw new AiToolException($"'{name}' is not a branch name.")
            : name;
    }

    private async Task<string> ExistingBranchAsync(ToolArguments arguments, CancellationToken ct)
    {
        var name = BranchName(arguments);
        var branches = await session.Git.GetBranchesAsync(ct).ConfigureAwait(false);

        return branches.Any(branch => branch.Name == name)
            ? name
            : throw new AiToolException($"There is no branch '{name}'. Call git_branches for the list.");
    }
}
