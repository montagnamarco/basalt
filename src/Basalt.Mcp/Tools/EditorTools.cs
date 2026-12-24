using System.Text;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>What only a server inside the IDE can do: see where the user is, and take them somewhere.</summary>
internal static class EditorTools
{
    private const int MaxSelection = 20_000;

    public static IEnumerable<McpTool> Create(WorkspaceSession session)
    {
        if (session.Editor is not { } editor) yield break;

        yield return new McpTool("get_editor_context", "See what the user is looking at",
            "Get the file in front of the user in Basalt, the caret, the selected text and the open files. Call it "
          + "when the user says 'this', 'here' or 'the selection'.",
            Schema.Empty(),
            async (_, _, ct) => new McpToolResult(
                Describe(session, await editor.GetStateAsync(ct).ConfigureAwait(false))));

        yield return new McpTool("open_in_editor", "Show a file to the user",
            "Open a file in Basalt at a line, to show the user a place in the code.",
            Schema.Object(
                [Schema.Path(), ("line", Schema.Integer("Line, 1-based; default 1.")),
                 ("column", Schema.Integer("Column, 1-based; default 1."))],
                "path"),
            async (arguments, _, ct) =>
            {
                var path = session.Sandbox.Resolve(arguments.Text("path"));
                if (!File.Exists(path)) throw new AiToolException($"'{arguments.Text("path")}' does not exist.");

                await editor
                    .ShowAsync(session.ToServicePath(path), arguments.OptionalInteger("line") ?? 1, arguments.OptionalInteger("column") ?? 1, ct)
                    .ConfigureAwait(false);

                return new McpToolResult($"Opened {session.Sandbox.Relative(path)}.");
            });
    }

    private static string Describe(WorkspaceSession session, EditorState state)
    {
        var text = new StringBuilder();

        // A file outside the solution or with secrets is on screen for the user, not for the model.
        if (state.ActiveFile is { } active && session.IsVisible(active))
        {
            text.Append($"Active file: {session.RelativeOf(active)}, caret at {state.CaretLine}:{state.CaretColumn}\n");

            if (state.SelectedText.Length > 0)
            {
                text.Append($"Selected, lines {state.SelectionStartLine}-{state.SelectionEndLine}:\n")
                    .Append(AiText.Truncate(state.SelectedText, MaxSelection, "\n(cut here)"))
                    .Append('\n');
            }
        }
        else
        {
            text.Append("No file of the workspace is active.\n");
        }

        text.Append("Open files:\n");

        foreach (var path in state.OpenFiles.Where(session.IsVisible))
        {
            var isUnsaved = state.UnsavedFiles.Contains(path);
            text.Append("- ").Append(session.RelativeOf(path)).Append(isUnsaved ? " (unsaved)" : "").Append('\n');
        }

        return text.ToString();
    }
}
