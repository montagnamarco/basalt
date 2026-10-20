using Microsoft.CodeAnalysis.Emit;

namespace Basalt.Workspace.HotReload;

/// <summary>What changed between two compilations of a project, in the terms hot reload can act on.</summary>
/// <param name="Edits">One update for each method or accessor whose body changed.</param>
/// <param name="UpdatedMembers">The edited members as "Type.Member", for the user to read.</param>
/// <param name="RestartReason">Set when the change cannot be applied while the program runs.</param>
public sealed record HotReloadAnalysis(
    IReadOnlyList<SemanticEdit> Edits,
    IReadOnlyList<string> UpdatedMembers,
    HotReloadRestartReason? RestartReason)
{
    /// <summary>Nothing that reaches the program changed.</summary>
    public static HotReloadAnalysis NoChanges { get; } = new([], [], null);

    public bool NeedsRestart => RestartReason is not null;

    public bool HasChanges => NeedsRestart || Edits.Count > 0;

    public static HotReloadAnalysis Restart(HotReloadRestartReason reason) => new([], [], reason);
}
