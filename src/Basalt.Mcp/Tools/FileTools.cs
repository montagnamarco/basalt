using System.Text.Json.Nodes;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>
/// Files: listing, reading, searching and editing.
///
/// The reading and the matching of edits are the IDE assistant's own, with its
/// sandbox; only what happens to an accepted edit differs, because here the
/// person approves the call in the client instead of a diff in the editor.
/// </summary>
internal sealed class FileTools(WorkspaceSession session)
{
    private readonly IReadOnlyDictionary<string, AiTool> _shared =
        new AiWorkspaceTools(session).Create().ToDictionary(tool => tool.Name);

    public IEnumerable<McpTool> Create(ChangeApplier changes)
    {
        yield return Share("list_files", "List files");
        yield return Share("read_file", "Read a file",
            "Read a file with line numbers ('  12| text'). Pass start_line and end_line (1-based, inclusive) "
          + "for part of a large file. A file must be read before its whole content is replaced.");
        yield return Share("search_text", "Search text");
        yield return Share("find_symbol", "Find a symbol");
        yield return Share("get_diagnostics", "Get compiler errors and warnings",
            "Get the errors and warnings of the Visual Basic compiler and of the Razor templates, for one file or, "
          + "without path, the whole solution. It checks the files as they are on disk now, without a build.");

        yield return new McpTool("preview_edits", "Preview edits",
            "Check edits and return their diff without writing anything. Takes the same arguments as apply_edits.",
            EditSchema(), (arguments, _, ct) => EditAsync(changes, arguments, apply: false, ct));

        yield return new McpTool("apply_edits", "Edit files",
            "Edit or create files. Each edit names a path and either replaces one exact piece of text (old_text must "
          + "occur exactly once; new_text replaces it) or gives the whole new content (content; to create a file, or "
          + "to replace one you have read). Edits to one file apply in order. All files are written, or none.",
            EditSchema(), (arguments, _, ct) => EditAsync(changes, arguments, apply: true, ct))
        {
            Requires = McpPermissions.Write,
            IsDestructive = true,
            IsReviewed = true
        };

        yield return new McpTool("move_file", "Move or rename a file",
            "Move or rename one file. It does not rename the types inside; use rename_symbol for that.",
            Schema.Object(
                [Schema.Path(), ("new_path", Schema.Text("New path, relative to the root; must not exist."))],
                "path", "new_path"),
            (arguments, _, ct) => MoveAsync(arguments, ct))
        {
            Requires = McpPermissions.Write
        };

        yield return new McpTool("delete_file", "Delete a file",
            "Delete one file permanently. Folders are refused.",
            Schema.Object([Schema.Path()], "path"),
            (arguments, _, ct) => DeleteAsync(arguments, ct))
        {
            Requires = McpPermissions.Write,
            IsDestructive = true
        };
    }

    /// <summary>
    /// Counts files as read after a tool wrote them. The caller was shown the
    /// change, and refusing its next edit as "changed since you read it" would
    /// be refusing it its own work.
    /// </summary>
    public async Task RememberAsync(IEnumerable<string> fullPaths, CancellationToken ct)
    {
        foreach (var path in fullPaths)
        {
            await _shared["read_file"]
                .Handler(new JsonObject { ["path"] = path, ["end_line"] = 1 }, ct)
                .ConfigureAwait(false);
        }
    }

    private McpTool Share(string name, string title, string? description = null)
    {
        var tool = _shared[name];
        var schema = (JsonObject)tool.InputSchema.DeepClone();
        schema["additionalProperties"] = false;

        return new McpTool(name, title, description ?? tool.Description, schema, async (arguments, progress, ct) =>
        {
            if (name is "find_symbol" or "get_diagnostics" && !session.IsLoaded) progress.Report("Loading the solution");

            // An empty optional argument means "none", as the other tools take it.
            var given = new JsonObject(arguments.Values
                .Where(argument => McpText(argument.Value) != "")
                .Select(argument => KeyValuePair.Create(argument.Key, argument.Value?.DeepClone())));

            if (tool.Validate(given) is { } problem) return new McpToolResult(problem, IsError: true);

            var result = await tool.Handler(given, ct).ConfigureAwait(false);
            return new McpToolResult(result.Content, result.IsError);
        });

        static string? McpText(JsonNode? node) => Protocol.McpProtocol.Text(node);
    }

    private static JsonObject EditSchema()
    {
        var edit = Schema.Object(
            [Schema.Path(),
             ("old_text", Schema.Text("Exact text to replace; occurs once in the file.")),
             ("new_text", Schema.Text("What replaces old_text.")),
             ("content", Schema.Text("The whole new content of the file."))],
            "path");

        return Schema.Object([("edits", Schema.List("The edits, in order.", edit))], "edits");
    }

    private async Task<McpToolResult> EditAsync(
        ChangeApplier changes, ToolArguments arguments, bool apply, CancellationToken ct)
    {
        var proposed = await _shared["propose_edits"].Handler(arguments.Values, ct).ConfigureAwait(false);

        if (proposed.Proposal is not { } proposal) return new McpToolResult(proposed.Content, proposed.IsError);

        var edits = proposal.Files
            .Select(file => new FileEdit(file.FilePath, file.IsNewFile ? null : file.OriginalText, file.NewText))
            .ToList();

        return await changes.FinishAsync("Edit", edits, apply, ct).ConfigureAwait(false);
    }

    private async Task<McpToolResult> MoveAsync(ToolArguments arguments, CancellationToken ct)
    {
        var source = ExistingFile(arguments.Text("path"));
        await RequireClosedAsync(source, ct).ConfigureAwait(false);
        var target = session.Sandbox.ResolveForWrite(arguments.Text("new_path"));

        // Changing only the case of a name finds the file itself on macOS and Windows.
        var isSameFile = string.Equals(source, target, Basalt.Workspace.PathIdentity.Comparison);
        if (!isSameFile && (File.Exists(target) || Directory.Exists(target)))
            throw new AiToolException($"'{session.Sandbox.Relative(target)}' already exists.");

        // Resolving gives the name on disk, which would undo a change of case.
        if (isSameFile) target = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileName(arguments.Text("new_path")));

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target);

        return new McpToolResult($"Moved {session.Sandbox.Relative(source)} to {session.Sandbox.Relative(target)}.");
    }

    private async Task<McpToolResult> DeleteAsync(ToolArguments arguments, CancellationToken ct)
    {
        var path = ExistingFile(arguments.Text("path"));
        await RequireClosedAsync(path, ct).ConfigureAwait(false);
        File.Delete(path);

        return new McpToolResult($"Deleted {session.Sandbox.Relative(path)}.");
    }

    /// <summary>
    /// A tab on a file that has gone would write it back at the next save,
    /// and what was typed in it would be lost without a word.
    /// </summary>
    private async Task RequireClosedAsync(string path, CancellationToken ct)
    {
        if (session.Editor is not { } editor) return;

        var state = await editor.GetStateAsync(ct).ConfigureAwait(false);

        if (state.OpenFiles.Any(open => Basalt.Workspace.PathIdentity.Same(open, path)))
            throw new AiToolException($"'{session.Sandbox.Relative(path)}' is open in Basalt. Ask the user to close it first.");
    }

    private string ExistingFile(string path)
    {
        // Resolving follows a link to its target, and moving or deleting that is not what was asked.
        var spelled = Path.GetFullPath(path, session.RootDirectory);
        if (File.Exists(spelled) && new FileInfo(spelled).LinkTarget is not null)
            throw new AiToolException($"'{path}' is a symbolic link.");

        var fullPath = session.Sandbox.ResolveForWrite(path);

        return File.Exists(fullPath)
            ? fullPath
            : throw new AiToolException($"'{path}' is not an existing file.");
    }
}
