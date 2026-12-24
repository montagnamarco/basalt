using System.Text.Json.Nodes;
using Basalt.Mcp.Protocol;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>What a tool answers.</summary>
/// <param name="Structured">The answer as JSON, for the tools that promise a shape.</param>
internal sealed record McpToolResult(string Text, bool IsError = false, JsonObject? Structured = null)
{
    /// <summary>
    /// The longest text returned. Clients cut or refuse very long answers
    /// (Claude Code at 25,000 tokens), and cutting here can say what to do.
    /// </summary>
    private const int MaxCharacters = 60_000;

    public JsonObject ToJson()
    {
        var text = Structured is null ? Shorten(Text) : McpProtocol.Serialize(Structured);

        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = IsError
        };

        if (Structured is not null) result["structuredContent"] = Structured.DeepClone();

        return result;
    }

    internal static string Shorten(string text) =>
        text.Length <= MaxCharacters
            ? text
            : AiText.Truncate(text, MaxCharacters, "\n(cut here; narrow the request to see the rest)");
}

internal delegate Task<McpToolResult> McpToolHandler(ToolArguments arguments, ProgressReporter progress, CancellationToken ct);

/// <summary>A tool with what clients need to know to decide whether to ask the user first.</summary>
internal sealed record McpTool(
    string Name, string Title, string Description, JsonObject InputSchema, McpToolHandler Handler)
{
    /// <summary>What the server must have been allowed for the tool to exist.</summary>
    public McpPermissions Requires { get; init; }

    /// <summary>
    /// The tool shows a change, and makes it when asked with <c>apply</c>.
    /// Without the write permission only the first half is there.
    /// </summary>
    public bool CanApply { get; init; }

    /// <summary>Inside the IDE the user sees the change and accepts it before it is made.</summary>
    public bool IsReviewed { get; init; }

    /// <summary>The tool may remove or overwrite something that cannot be had back.</summary>
    public bool IsDestructive { get; init; }

    public bool IsIdempotent { get; init; }

    /// <summary>
    /// The tool runs code or restores packages, so other machines may be
    /// reached though the server's own network tools were not allowed.
    /// </summary>
    public bool IsOpenWorld => Requires.HasFlag(McpPermissions.Network) || Requires.HasFlag(McpPermissions.Execute);

    public JsonObject? OutputSchema { get; init; }

    public bool IsReadOnly(McpPermissions granted) =>
        (Requires & (McpPermissions.Write | McpPermissions.Execute)) == 0
        && !(CanApply && granted.HasFlag(McpPermissions.Write));

    public JsonObject Describe(McpPermissions granted)
    {
        var isReadOnly = IsReadOnly(granted);

        var description = new JsonObject
        {
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["inputSchema"] = InputSchema.DeepClone(),

            // All four, always: the defaults are the alarming ones, and OpenAI asks for them.
            ["annotations"] = new JsonObject
            {
                ["title"] = Title,
                ["readOnlyHint"] = isReadOnly,
                ["destructiveHint"] = !isReadOnly && IsDestructive,
                ["idempotentHint"] = isReadOnly || IsIdempotent,
                ["openWorldHint"] = IsOpenWorld
            }
        };

        if (OutputSchema is not null) description["outputSchema"] = OutputSchema.DeepClone();

        return description;
    }
}

/// <summary>The arguments of a call, already checked against the tool's schema.</summary>
internal sealed class ToolArguments(JsonObject values)
{
    public JsonObject Values { get; } = values;

    public string Text(string name) => OptionalText(name) ?? throw new AiToolException($"{name} is required.");

    /// <summary>A text argument; clients that must fill in every argument send "" for "none".</summary>
    public string? OptionalText(string name)
    {
        var text = Values[name]?.GetValue<string>();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public bool Flag(string name) => Values[name]?.GetValue<bool>() ?? false;

    public int Integer(string name) => OptionalInteger(name) ?? throw new AiToolException($"{name} is required.");

    public int? OptionalInteger(string name) =>
        AiSchema.TryNumber(Values[name]) is { } number
            ? (int)Math.Clamp(number, int.MinValue, int.MaxValue)
            : null;

    public IReadOnlyList<string> Texts(string name) =>
        Values[name] is JsonArray items ? [.. items.Select(item => item!.GetValue<string>())] : [];
}

/// <summary>Short forms for writing input schemas.</summary>
internal static class Schema
{
    public static JsonObject Object(IEnumerable<(string Name, JsonObject Schema)> properties, params string[] required)
    {
        var schema = AiSchema.Object(properties, required);
        schema["additionalProperties"] = false;
        return schema;
    }

    public static JsonObject Empty() => Object([]);

    public static JsonObject Text(string description) => AiSchema.Property("string", description);

    public static JsonObject Integer(string description) => AiSchema.Property("integer", description);

    public static JsonObject Flag(string description) => AiSchema.Property("boolean", description);

    public static JsonObject Choice(string description, IEnumerable<string> values)
    {
        var schema = Text(description);
        schema["enum"] = new JsonArray([.. values.Select(value => (JsonNode)JsonValue.Create(value)!)]);
        return schema;
    }

    public static JsonObject Texts(string description) => List(description, new JsonObject { ["type"] = "string" });

    public static JsonObject List(string description, JsonObject items)
    {
        var schema = AiSchema.Property("array", description);
        schema["items"] = items;
        return schema;
    }

    public static (string, JsonObject) Path(string description = "File, relative to the workspace root.") =>
        ("path", Text(description));

    public static (string, JsonObject) Apply() =>
        ("apply", Flag("Write the change. Default false: only return the diff."));
}
