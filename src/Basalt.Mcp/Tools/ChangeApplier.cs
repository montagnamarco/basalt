using System.Text;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Refactoring;

namespace Basalt.Mcp.Tools;

/// <summary>Shows a change as a diff and, when asked and allowed, writes it.</summary>
internal sealed class ChangeApplier(WorkspaceSession session, FileTools files, McpPermissions granted)
{
    private readonly WorkspaceWriter _writer = new(session.Sandbox);

    public async Task<McpToolResult> FinishAsync(RefactoringPreview preview, bool apply, CancellationToken ct)
    {
        if (preview.Problem is { } problem) return new McpToolResult(problem, IsError: true);

        var edits = preview.Changes
            .Where(change => change.OriginalText != change.NewText || !File.Exists(change.FilePath))
            .Select(change => new FileEdit(
                change.FilePath,
                File.Exists(change.FilePath) ? change.OriginalText : null,
                change.NewText))
            .ToList();

        return await FinishAsync(preview.Title, edits, apply, ct).ConfigureAwait(false);
    }

    public async Task<McpToolResult> FinishAsync(
        string title, IReadOnlyList<FileEdit> edits, bool apply, CancellationToken ct)
    {
        if (edits.Count == 0) return new McpToolResult($"{title}: nothing to change.");

        if (apply && !granted.HasFlag(McpPermissions.Write))
            throw new AiToolException("The server is read only. Call without apply, or start it with --allow write.");

        // Checked for a preview too, which would otherwise show a change that cannot be made.
        foreach (var edit in edits) _ = session.Sandbox.ResolveForWrite(edit.FullPath);

        if (apply && session.Editor is { } editor)
            return await ReviewAsync(editor, title, edits, ct).ConfigureAwait(false);

        if (apply)
        {
            await _writer.WriteAsync(edits, ct).ConfigureAwait(false);
            await files.RememberAsync(edits.Select(edit => edit.FullPath), ct).ConfigureAwait(false);
        }

        var text = new StringBuilder();
        text.Append(title).Append(": ")
            .Append(apply ? "written to " : "not written yet, would change ")
            .Append(edits.Count).Append(edits.Count == 1 ? " file\n\n" : " files\n\n");

        foreach (var edit in edits)
        {
            var relative = session.Sandbox.Relative(session.Sandbox.Resolve(edit.FullPath));
            text.Append(TextDiff.Unified(relative, edit.OriginalText ?? "", edit.NewText)).Append('\n');
        }

        return new McpToolResult(text.ToString());
    }

    /// <summary>
    /// Inside the IDE the user decides on the diff there, file by file, and
    /// the answer says what became of each.
    /// </summary>
    private async Task<McpToolResult> ReviewAsync(
        IEditorHost editor, string title, IReadOnlyList<FileEdit> edits, CancellationToken ct)
    {
        var changeSet = new AiChangeSet(title, [.. edits.Select(edit =>
        {
            var path = session.Sandbox.ResolveForWrite(edit.FullPath);

            return new AiFileChange(session.ToServicePath(path), session.Sandbox.Relative(path), edit.OriginalText ?? "", edit.NewText)
            {
                IsNewFile = edit.OriginalText is null
            };
        })]);

        await editor.ReviewAsync(changeSet, ct).ConfigureAwait(false);

        var accepted = changeSet.Files.Where(file => file.State == AiChangeState.Accepted).ToList();
        await files.RememberAsync(accepted.Select(file => file.FilePath), ct).ConfigureAwait(false);

        var state = await editor.GetStateAsync(ct).ConfigureAwait(false);
        var text = new StringBuilder("The user reviewed the change in Basalt.\n");

        foreach (var file in changeSet.Files)
        {
            text.Append($"{file.RelativePath}: {file.State.ToString().ToLowerInvariant()}")
                .Append(file.Problem is null ? "" : $" ({file.Problem})")
                .Append(accepted.Contains(file) && state.UnsavedFiles.Contains(file.FilePath)
                    ? " (in the editor, not saved: the file has the user's own unsaved edits)"
                    : "")
                .Append('\n');
        }

        if (accepted.Count < changeSet.Files.Count)
            text.Append("Do not propose a rejected change again unchanged; ask the user what they want instead.\n");

        return new McpToolResult(text.ToString(), IsError: accepted.Count == 0);
    }
}
