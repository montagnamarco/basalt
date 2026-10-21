using Basalt.Core.Services;

namespace Basalt.Workspace.SourceControl;

/// <summary>What a name on a commit points at, which decides how it is drawn.</summary>
public enum HistoryRefKind { LocalBranch, RemoteBranch, Tag, Other }

/// <summary>A branch, tag or other name pointing at a commit.</summary>
/// <param name="Name">The name without its "refs/heads/" style prefix.</param>
/// <param name="IsHead">True for the branch or commit the working tree is on.</param>
public sealed record HistoryRef(string Name, HistoryRefKind Kind, bool IsHead);

/// <summary>One row of the history: a commit with everything the list shows.</summary>
public sealed record HistoryCommit(
    string Sha,
    IReadOnlyList<string> Parents,
    string Author,
    DateTimeOffset When,
    string Subject,
    IReadOnlyList<HistoryRef> Refs)
{
    /// <summary>The abbreviation people read and type.</summary>
    public string ShortSha => Sha.Length > 8 ? Sha[..8] : Sha;

    public HistoryNode Node => new(Sha, Parents);
}

/// <summary>A file a commit changed, as the history's detail list shows it.</summary>
/// <param name="OldPath">Where a renamed file came from, otherwise null.</param>
public sealed record CommitFileChange(string Path, FileChangeKind Kind, string? OldPath = null);
