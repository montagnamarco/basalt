using System.Text.Json.Nodes;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>
/// Forgiving reads of what an agent sent. Agents add fields and change shapes
/// between versions, so a missing or differently typed member is "not there",
/// never an exception.
/// </summary>
internal static class AgentJson
{
    public static JsonNode? Get(this JsonNode? node, string name) =>
        node is JsonObject obj && obj.TryGetPropertyValue(name, out var value) ? value : null;

    public static string? Text(this JsonNode? node, string name) =>
        node.Get(name) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static bool Flag(this JsonNode? node, string name) =>
        node.Get(name) is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    public static long? Number(this JsonNode? node, string name) =>
        node.Get(name) is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    public static JsonObject? Object(this JsonNode? node, string name) => node.Get(name) as JsonObject;

    /// <summary>The elements of an array member; empty when it is missing or not an array.</summary>
    public static IReadOnlyList<JsonNode> Items(this JsonNode? node, string name) =>
        node.Get(name) is JsonArray array ? array.OfType<JsonNode>().ToList() : [];

    /// <summary>An identifier that may be written as a string or a number.</summary>
    public static string? AsIdentifier(this JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text)) return text;
        if (value.TryGetValue<long>(out var number)) return number.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return null;
    }

    /// <summary>A copy that can be placed in another message: a node cannot have two parents.</summary>
    public static JsonNode? Copy(this JsonNode? node) => node?.DeepClone();

    /// <summary>Cuts a long text so a runaway command output cannot flood the panel.</summary>
    public static string Cap(string text, int limit = 20_000) =>
        text.Length <= limit ? text : string.Concat(text.AsSpan(0, limit), "…");
}
