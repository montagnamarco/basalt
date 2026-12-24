using System.Text.Json.Nodes;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>What a person can attach to a conversation: the workspace, its problems and any file.</summary>
internal sealed class ResourceCatalog(WorkspaceSession session, McpPermissions granted)
{
    private const string WorkspaceUri = "basalt://workspace/info";
    private const string DiagnosticsUri = "basalt://workspace/diagnostics";
    private const string FilePrefix = "basalt://file/";
    private const string PlainText = "text/plain";

    public static JsonArray List() =>
    [
        Describe("uri", WorkspaceUri, "workspace", "Workspace", "Root, solution, projects and Git branch."),
        Describe("uri", DiagnosticsUri, "diagnostics", "Problems", "Errors and warnings of the whole solution.")
    ];

    public static JsonArray ListTemplates() =>
    [
        Describe("uriTemplate", FilePrefix + "{+path}", "file", "File", "A file of the workspace, by its path relative to the root.")
    ];

    public static string UriOf(string relativePath) =>
        FilePrefix + string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString));

    /// <summary>The contents of a resource, or null when there is none by that address.</summary>
    public async Task<JsonObject?> ReadAsync(string uri, CancellationToken ct)
    {
        var text = uri switch
        {
            WorkspaceUri => await WorkspaceTools.DescribeAsync(session, granted, ct).ConfigureAwait(false),
            DiagnosticsUri => await DiagnosticsAsync(ct).ConfigureAwait(false),
            _ when uri.StartsWith(FilePrefix, StringComparison.Ordinal) =>
                await ReadFileAsync(Uri.UnescapeDataString(uri[FilePrefix.Length..]), ct).ConfigureAwait(false),
            _ => null
        };

        if (text is null) return null;

        return new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["uri"] = uri, ["mimeType"] = PlainText, ["text"] = text })
        };
    }

    /// <summary>A file's text, or null when it does not exist.</summary>
    /// <exception cref="AiToolException">The file is outside the workspace, secret, binary or too large.</exception>
    public static async Task<string?> ReadTextAsync(WorkspaceSession session, string path, CancellationToken ct)
    {
        var fullPath = session.Sandbox.Resolve(path);
        if (!File.Exists(fullPath)) return null;

        if (new FileInfo(fullPath).Length > AiWorkspaceTools.MaxFileBytes)
            throw new AiToolException($"'{path}' is too large; read part of it with read_file.");

        var text = await session.ReadTextAsync(fullPath, ct).ConfigureAwait(false);
        return text.Contains('\0') ? throw new AiToolException($"'{path}' is a binary file.") : text;
    }

    /// <summary>Paths for a client to offer while one is typed: those that start with the text, then those that contain it.</summary>
    public IReadOnlyList<string> MatchingPaths(string typed, int limit, CancellationToken ct)
    {
        var matching = new List<string>();

        foreach (var file in AiWorkspaceTools.EnumerateFiles(session.RootDirectory))
        {
            ct.ThrowIfCancellationRequested();

            var relative = session.Sandbox.Relative(file);
            if (relative.Contains(typed, StringComparison.OrdinalIgnoreCase)) matching.Add(relative);
        }

        return [.. matching
            .OrderBy(path => path.StartsWith(typed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.Ordinal)
            .Take(limit)];
    }

    private async Task<string?> ReadFileAsync(string path, CancellationToken ct)
    {
        try
        {
            return await ReadTextAsync(session, path, ct).ConfigureAwait(false);
        }
        catch (AiToolException)
        {
            // Refused and absent look the same, so an address cannot be used to probe for files.
            return null;
        }
    }

    private async Task<string> DiagnosticsAsync(CancellationToken ct)
    {
        try
        {
            var found = await session.GetDiagnosticsAsync(null, ct).ConfigureAwait(false);
            var visible = found.Where(item => item.FilePath is null || session.IsVisible(item.FilePath));

            var lines = visible.Select(item => item.FilePath is null
                ? $"{item.Severity} {item.Id}: {item.Message}"
                : $"{session.Sandbox.Relative(item.FilePath)}({item.Line},{item.Column}): {item.Severity} {item.Id}: {item.Message}");

            return McpToolResult.Shorten(string.Join('\n', lines.DefaultIfEmpty("No errors or warnings.")));
        }
        catch (AiToolException error)
        {
            return error.Message;
        }
    }

    private static JsonObject Describe(string addressName, string address, string name, string title, string description) => new()
    {
        [addressName] = address,
        ["name"] = name,
        ["title"] = title,
        ["description"] = description,
        ["mimeType"] = PlainText
    };
}
