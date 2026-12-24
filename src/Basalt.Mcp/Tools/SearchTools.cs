using System.Text.Json.Nodes;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>
/// The pair of tools ChatGPT's connectors and deep research look for by name:
/// <c>search</c> takes one query and <c>fetch</c> one identifier, and both
/// answer in the shapes OpenAI prescribes.
/// </summary>
internal sealed class SearchTools(WorkspaceSession session)
{
    private const int MaxResults = 20;
    private const long MaxSearchedBytes = 512 * 1024;

    /// <summary>The text is sent twice, as text and as structure, and clients refuse very long answers.</summary>
    private const int MaxFetchedCharacters = 60_000;

    /// <summary>A word in the file's name says more about the file than the same word in its text.</summary>
    private const int NameWeight = 5;

    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("search", "Search the workspace",
            "Find the files most relevant to a few words, by name and content. Returns identifiers for fetch. "
          + "For exact text or a pattern use search_text; for declarations use find_symbol.",
            Schema.Object([("query", Schema.Text("Words to look for."))], "query"),
            (arguments, _, ct) => SearchAsync(arguments.Text("query"), ct))
        {
            OutputSchema = Schema.Object(
                [("results", Schema.List("Best match first.", ResultSchema()))], "results")
        };

        yield return new McpTool("fetch", "Fetch a file",
            "Get the whole text of a file found by search.",
            Schema.Object([("id", Schema.Text("The id of a search result."))], "id"),
            (arguments, _, ct) => FetchAsync(arguments.Text("id"), ct))
        {
            OutputSchema = Schema.Object(
                [("id", Schema.Text("The identifier asked for.")),
                 ("title", Schema.Text("The file's name.")),
                 ("text", Schema.Text("The file's text.")),
                 ("url", Schema.Text("The file as a resource of this server.")),
                 ("metadata", new JsonObject { ["type"] = "object", ["description"] = "Facts about the file." })],
                "id", "title", "text", "url")
        };
    }

    private static JsonObject ResultSchema() => Schema.Object(
        [("id", Schema.Text("Identifier for fetch.")),
         ("title", Schema.Text("The file's path.")),
         ("url", Schema.Text("The file as a resource of this server."))],
        "id", "title", "url");

    private async Task<McpToolResult> SearchAsync(string query, CancellationToken ct)
    {
        var words = query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ranked = new List<(string Path, int Score)>();

        var buffers = await session.SnapshotOpenBuffersAsync(ct).ConfigureAwait(false);

        foreach (var file in AiWorkspaceTools.EnumerateFiles(session.RootDirectory))
        {
            ct.ThrowIfCancellationRequested();

            var relative = session.Sandbox.Relative(file);
            var text = buffers.TryGetValue(file, out var edited) ? edited : ReadSearchable(file);

            var score = words.Count(word => relative.Contains(word, StringComparison.OrdinalIgnoreCase)) * NameWeight
                + words.Count(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

            if (score > 0) ranked.Add((relative, score));
        }

        var results = ranked
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Path, StringComparer.Ordinal)
            .Take(MaxResults)
            .Select(match => (JsonNode)new JsonObject
            {
                ["id"] = match.Path,
                ["title"] = match.Path,
                ["url"] = ResourceCatalog.UriOf(match.Path)
            });

        return new McpToolResult("", Structured: new JsonObject { ["results"] = new JsonArray([.. results]) });
    }

    private async Task<McpToolResult> FetchAsync(string id, CancellationToken ct)
    {
        var text = await ResourceCatalog.ReadTextAsync(session, id, ct).ConfigureAwait(false)
            ?? throw new AiToolException($"'{id}' does not exist.");

        var isCut = text.Length > MaxFetchedCharacters;

        return new McpToolResult("", Structured: new JsonObject
        {
            ["id"] = id,
            ["title"] = Path.GetFileName(id),
            ["text"] = isCut ? AiText.Truncate(text, MaxFetchedCharacters, "\n(cut here; use read_file)") : text,
            ["url"] = ResourceCatalog.UriOf(id),
            ["metadata"] = new JsonObject { ["path"] = id, ["truncated"] = isCut ? "true" : "false" }
        });
    }

    private static string ReadSearchable(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxSearchedBytes) return "";

            var text = File.ReadAllText(path);
            return text.Contains('\0') ? "" : text;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
