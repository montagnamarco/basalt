namespace Basalt.Mcp.Workspace;

/// <summary>When each file that matters to the language service was last written.</summary>
internal sealed record WorkspaceSnapshot(
    IReadOnlyDictionary<string, DateTime> Sources,
    IReadOnlyDictionary<string, DateTime> Projects)
{
    /// <summary>
    /// Whether the same projects would load with the same files. A source file
    /// added or removed counts: SDK projects include them by pattern.
    /// </summary>
    public bool HasSameStructure(WorkspaceSnapshot other) =>
        Sources.Count == other.Sources.Count
        && Sources.Keys.All(other.Sources.ContainsKey)
        && Projects.Count == other.Projects.Count
        && Projects.All(entry => other.Projects.TryGetValue(entry.Key, out var written) && written == entry.Value);

    /// <summary>The source files in both that were written since; an added one is a change of structure.</summary>
    public IEnumerable<string> ChangedSources(WorkspaceSnapshot newer) =>
        newer.Sources
            .Where(entry => Sources.TryGetValue(entry.Key, out var written) && written != entry.Value)
            .Select(entry => entry.Key);
}
