using System.Text.Json.Nodes;
using Basalt.Mcp.Protocol;

namespace Basalt.Mcp.Tools;

/// <summary>
/// Ready-made requests a person picks in the client, where they appear as
/// slash commands. They say which tools lead to a good answer.
/// </summary>
internal sealed class PromptCatalog
{
    private sealed record Prompt(string Name, string Title, string Description, bool TakesPath, string Text);

    private static readonly IReadOnlyList<Prompt> Prompts =
    [
        new("explain_file", "Explain a file", "Explain what a file does and how it fits in the solution.", TakesPath: true,
            "Explain {path}. Read it, use document_symbols for its structure and find_references to see who uses its main "
          + "types. Say what it is for, how it works and what to be careful about when changing it."),
        new("fix_problems", "Fix the problems", "Find and fix the compiler errors of the solution.", TakesPath: false,
            "Call get_diagnostics and fix the errors, starting from those that cause others. Look at list_code_actions "
          + "before writing a fix by hand. After each change call get_diagnostics again. Finish with a summary of what "
          + "was wrong and what you changed."),
        new("review_changes", "Review my changes", "Review the uncommitted changes.", TakesPath: false,
            "Review the uncommitted changes: git_status, then git_diff with and without staged. Check the callers of "
          + "changed members with find_references and call get_diagnostics. Report real defects only, most serious "
          + "first, each with its file and line and the case in which it fails. Change nothing."),
        new("write_tests", "Write tests", "Write unit tests for a file.", TakesPath: true,
            "Write unit tests in Visual Basic for {path}. Look at the existing test project and follow its framework and "
          + "style. Cover the normal case, the limits and the errors. Run them with run_tests if that tool is there, "
          + "and report a defect you find instead of writing a test that accepts it."),
        new("document_file", "Document a file", "Add XML documentation comments to a file's public members.", TakesPath: true,
            "Add XML documentation comments to the public members of {path} that lack them. Say what a caller cannot see "
          + "from the signature; do not repeat the names. Change nothing but comments.")
    ];

    public static JsonArray List() => new([.. Prompts.Select(prompt => (JsonNode)Describe(prompt))]);

    public JsonObject Get(string name, JsonObject arguments)
    {
        var prompt = Prompts.FirstOrDefault(candidate => candidate.Name == name)
            ?? throw new McpException(McpProtocol.InvalidParams, $"Unknown prompt: {name}");

        var path = McpProtocol.Text(arguments["path"]);
        if (prompt.TakesPath && string.IsNullOrWhiteSpace(path))
            throw new McpException(McpProtocol.InvalidParams, "path is required.");

        return new JsonObject
        {
            ["description"] = prompt.Description,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = prompt.Text.Replace("{path}", path) }
            })
        };
    }

    private static JsonObject Describe(Prompt prompt)
    {
        var arguments = new JsonArray();

        if (prompt.TakesPath)
        {
            arguments.Add(new JsonObject
            {
                ["name"] = "path",
                ["description"] = "File, relative to the workspace root.",
                ["required"] = true
            });
        }

        return new JsonObject
        {
            ["name"] = prompt.Name,
            ["title"] = prompt.Title,
            ["description"] = prompt.Description,
            ["arguments"] = arguments
        };
    }
}
