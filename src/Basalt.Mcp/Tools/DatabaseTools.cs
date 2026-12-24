using System.Text;
using Basalt.Data;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>SQLite files of the workspace.</summary>
internal sealed class DatabaseTools(WorkspaceSession session)
{
    private const int DefaultRows = 100;
    private const int MaxRows = 1000;

    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("db_schema", "Describe a SQLite database",
            "List the tables and views of a SQLite file with their columns.",
            Schema.Object([Schema.Path("Database file, relative to the root.")], "path"), DescribeAsync);

        // SQL is code: ATTACH reaches any database file on the machine, so
        // the folder the other tools are confined to does not hold it.
        yield return new McpTool("db_query", "Run SQL on a SQLite database",
            "Run SQL on a SQLite file and return the rows. Statements that change data take effect "
          + "at once, and SQL can reach other database files on the machine through ATTACH.",
            Schema.Object(
                [Schema.Path("Database file, relative to the root."),
                 ("sql", Schema.Text("The SQL to run.")),
                 ("max_rows", Schema.Integer($"Default {DefaultRows}, at most {MaxRows}."))],
                "path", "sql"),
            QueryAsync)
        {
            Requires = McpPermissions.Execute,
            IsDestructive = true
        };
    }

    private async Task<McpToolResult> DescribeAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        await using var client = await OpenAsync(arguments, ct).ConfigureAwait(false);
        var tables = await client.GetTablesAsync(ct).ConfigureAwait(false);

        return new McpToolResult(tables.Count == 0
            ? "The database has no tables."
            : string.Join('\n', tables.Select(table =>
                $"{table.Name}({string.Join(", ", table.Columns.Select(column => $"{column.Name} {column.Type}".Trim()))})")));
    }

    private async Task<McpToolResult> QueryAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        await using var client = await OpenAsync(arguments, ct).ConfigureAwait(false);
        var result = await client.ExecuteAsync(arguments.Text("sql"), ct).ConfigureAwait(false);

        if (result.IsCount) return new McpToolResult($"{result.Affected} row(s) affected.");

        var limit = Math.Clamp(arguments.OptionalInteger("max_rows") ?? DefaultRows, 1, MaxRows);
        var text = new StringBuilder();

        text.Append(string.Join('\t', result.Columns.Select(column => column.Name))).Append('\n');

        foreach (var row in result.Rows.Take(limit))
            text.Append(string.Join('\t', row.Select(value => value ?? "NULL"))).Append('\n');

        if (result.Rows.Count > limit) text.Append($"(showing {limit} rows; raise max_rows or narrow the query)\n");

        return new McpToolResult(text.ToString());
    }

    private async Task<DatabaseClient> OpenAsync(ToolArguments arguments, CancellationToken ct)
    {
        var path = session.Sandbox.Resolve(arguments.Text("path"));
        if (!File.Exists(path)) throw new AiToolException($"'{arguments.Text("path")}' does not exist.");

        var client = new DatabaseClient();

        try
        {
            await client.OpenAsync(path, ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
