namespace Basalt.Core.Services;

public enum FileChangeKind { Added, Modified, Deleted, Renamed, Untracked, Conflicted }

/// <summary>One changed file, as git status reports it.</summary>
/// <param name="OldPath">Where a renamed or copied file came from, or null; without it a diff shows the file as new.</param>
public sealed record FileChange(string Path, FileChangeKind Kind, bool Staged, string? OldPath = null);

/// <summary>A branch, and where it stands against the one it tracks.</summary>
public sealed record BranchInfo(
    string Name,
    bool IsCurrent,
    bool IsRemote,
    string? Upstream = null,
    int Ahead = 0,
    int Behind = 0);

/// <summary>
/// How the branch stands against the remote it tracks.
/// </summary>
/// <param name="Upstream">
/// The remote branch, or null when there is none — a branch never pushed has
/// nothing to be ahead or behind of, and saying "0 ahead, 0 behind" about one
/// claims it is in step with something that does not exist.
/// </param>
/// <param name="Ahead">Commits here that the remote does not have.</param>
/// <param name="Behind">Commits on the remote that are not here.</param>
public sealed record UpstreamState(string? Upstream, int Ahead, int Behind)
{
    /// <summary>Nothing to push and nothing to pull.</summary>
    public bool IsInStep => Ahead == 0 && Behind == 0;

    /// <summary>A branch with no remote counterpart yet.</summary>
    public bool IsUntracked => Upstream is null;
}

/// <summary>Integration with git for the repository that contains the solution.</summary>
public interface ISourceControlService
{
    Task<bool> IsRepositoryAsync(string path, CancellationToken ct = default);
    Task<string?> GetCurrentBranchAsync(CancellationToken ct = default);

    /// <summary>
    /// How far the branch is ahead of and behind the remote it tracks.
    /// </summary>
    /// <remarks>
    /// Counted against what was last fetched, not against the remote itself:
    /// this asks git nothing over the network, so it can be called on every
    /// refresh. Being behind therefore means behind as of the last fetch,
    /// which is what every other client shows too.
    /// </remarks>
    Task<UpstreamState> GetUpstreamStateAsync(CancellationToken ct = default);
    Task<IReadOnlyList<FileChange>> GetStatusAsync(CancellationToken ct = default);

    /// <summary>The diff of one file; <paramref name="oldPath"/> is the name it had before a rename.</summary>
    Task<string> GetDiffAsync(string filePath, bool staged, string? oldPath = null, CancellationToken ct = default);
    Task StageAsync(IReadOnlyList<string> paths, CancellationToken ct = default);
    Task UnstageAsync(IReadOnlyList<string> paths, CancellationToken ct = default);
    /// <summary>
    /// Records a commit.
    ///
    /// <paramref name="amend"/> replaces the previous commit instead of adding
    /// one, which is how a message is corrected or a forgotten file included.
    /// </summary>
    Task CommitAsync(string message, bool amend = false, CancellationToken ct = default);

    /// <summary>The message of the last commit, for amending it.</summary>
    Task<string?> GetLastCommitMessageAsync(CancellationToken ct = default);

    Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(CancellationToken ct = default);
    Task CreateBranchAsync(string name, bool checkout = true, CancellationToken ct = default);
    Task CheckoutAsync(string name, CancellationToken ct = default);
    Task DeleteBranchAsync(string name, bool force = false, CancellationToken ct = default);
    Task MergeAsync(string branch, CancellationToken ct = default);

    /// <summary>Undoes changes to a file, in the working tree and the index.</summary>
    Task DiscardChangesAsync(IReadOnlyList<string> paths, CancellationToken ct = default);

    Task<string> FetchAsync(CancellationToken ct = default);
    Task<string> PullAsync(CancellationToken ct = default);
    Task<string> PushAsync(CancellationToken ct = default);
}
