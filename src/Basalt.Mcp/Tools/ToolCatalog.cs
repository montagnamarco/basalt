using System.Text.Json.Nodes;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>Every tool the server has, and the way one is run.</summary>
internal sealed class ToolCatalog
{
    private readonly IReadOnlyList<McpTool> _all;
    private readonly WorkspaceSession _session;
    private readonly McpPermissions _granted;
    private readonly Action<string> _log;

    // Two edits at once would each be checked against files the other is changing.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public ToolCatalog(WorkspaceSession session, McpPermissions granted, Action<string> log)
    {
        _session = session;
        _granted = granted;
        _log = log;

        var files = new FileTools(session);
        var changes = new ChangeApplier(session, files, granted);

        // Sorted, because clients cache their prompt against the list.
        _all =
        [
            .. new[]
            {
                files.Create(changes),
                new WorkspaceTools(session, granted).Create(),
                new SearchTools(session).Create(),
                new CodeTools(session).Create(),
                new RefactoringTools(session, changes).Create(),
                new RazorTools(session).Create(),
                new ProjectTools(session, changes).Create(),
                new BuildTools(session).Create(),
                new GitTools(session).Create(),
                new PackageTools(session, changes).Create(),
                new DatabaseTools(session).Create(),
                EditorTools.Create(session)
            }
            .SelectMany(group => group)
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)
        ];
    }

    public IEnumerable<McpTool> Available => _all.Where(IsGranted);

    public McpTool? Find(string name) => Available.FirstOrDefault(tool => tool.Name == name);

    public string ExplainMissing(string name) =>
        _all.FirstOrDefault(tool => tool.Name == name) is { } withheld
            ? $"Tool '{name}' needs the server to be started with --allow {withheld.Requires.ToString().ToLowerInvariant().Replace(" ", "")}."
            : $"Unknown tool: {name}";

    public JsonArray Describe() => new([.. Available.Select(tool => (JsonNode)tool.Describe(_granted))]);

    /// <summary>
    /// Runs a tool. What goes wrong inside it is an answer the model reads and
    /// reacts to, not a protocol error, which clients hide from the model.
    /// </summary>
    public async Task<McpToolResult> CallAsync(
        McpTool tool, JsonObject arguments, ProgressReporter progress, CancellationToken ct)
    {
        if (FindProblem(tool, arguments) is { } problem) return new McpToolResult(problem, IsError: true);

        // Builds and runs queue on the build gate instead: holding this one
        // for a long run would stop every edit.
        var changesFiles = !tool.IsReadOnly(_granted) && !tool.Requires.HasFlag(McpPermissions.Execute);
        if (changesFiles) await _writeGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await tool.Handler(new ToolArguments(arguments), progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AiToolException error)
        {
            return new McpToolResult(error.Message, IsError: true);
        }
        catch (Exception error)
        {
            _log($"{tool.Name} failed: {error}");
            return new McpToolResult($"{tool.Name} failed: {error.Message}", IsError: true);
        }
        finally
        {
            if (changesFiles) _writeGate.Release();

            await progress.FlushAsync().ConfigureAwait(false);
            await LeaveServiceCurrentAsync().ConfigureAwait(false);
        }
    }

    private async Task LeaveServiceCurrentAsync()
    {
        try
        {
            await _session.LeaveServiceCurrentAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The tool has its answer by now, and this must not replace it.
            _log($"The editors' text could not be sent to the language service: {error.Message}");
        }
    }

    private bool IsGranted(McpTool tool) => (tool.Requires & ~_granted) == 0;

    private static string? FindProblem(McpTool tool, JsonObject arguments)
    {
        if (AiSchema.Validate(arguments, tool.InputSchema, "arguments") is { } problem) return problem;

        // A misspelled optional argument would otherwise be ignored in silence.
        var known = (JsonObject)tool.InputSchema["properties"]!;
        var unknown = arguments.Select(argument => argument.Key).Where(name => !known.ContainsKey(name)).ToList();

        return unknown.Count == 0
            ? null
            : $"Unknown argument: {string.Join(", ", unknown)}. "
              + $"{tool.Name} takes: {string.Join(", ", known.Select(property => property.Key))}.";
    }
}
