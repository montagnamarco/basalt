using Basalt.Core.Localization;
using Basalt.Core.Services;

namespace Basalt.Shell.Git;

/// <summary>What a diff tab compares.</summary>
internal enum GitDiffSource
{
    /// <summary>The working file against the index.</summary>
    Unstaged,

    /// <summary>The index against the last commit.</summary>
    Staged,

    /// <summary>One file of a commit against the commit's first parent.</summary>
    Commit
}

/// <summary>
/// What makes a diff tab the same tab: opening the same key again brings the
/// existing tab to the front instead of opening a second one.
/// </summary>
/// <param name="Path">The file as git reports it.</param>
/// <param name="Sha">The commit, for the diff of a file in a commit.</param>
/// <remarks>
/// The staged and the unstaged side of one file are different keys, because
/// they are different diffs that can both be open at once.
/// </remarks>
internal sealed record GitDiffKey(GitDiffSource Source, string Path, string? Sha = null)
{
    public bool IsWorkingTree => Source != GitDiffSource.Commit;

    public static GitDiffKey ForChange(FileChange change) =>
        new(change.Staged ? GitDiffSource.Staged : GitDiffSource.Unstaged, change.Path);

    public static GitDiffKey ForCommitFile(string sha, string path) => new(GitDiffSource.Commit, path, sha);

    /// <summary>The tab's title, which says that it is a diff and of what.</summary>
    public string Title
    {
        get
        {
            var name = System.IO.Path.GetFileName(Path);
            var shortSha = Sha is { Length: > 8 } sha ? sha[..8] : Sha ?? "";

            return Source switch
            {
                GitDiffSource.Staged => Localizer.Get(StringKeys.GitDiffTabStaged, name),
                GitDiffSource.Unstaged => Localizer.Get(StringKeys.GitDiffTabChanges, name),
                _ => Localizer.Get(StringKeys.GitDiffTabCommitFile, name, shortSha)
            };
        }
    }

    /// <summary>A stable id for the dock, unique per key.</summary>
    public string DockId => $"git-diff|{Source}|{Sha}|{Path}";
}
