using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>Reading the history of a repository the way the History document does.</summary>
internal static class GitHistoryTesting
{
    /// <summary>Every commit of every branch, children before parents.</summary>
    public static async Task<List<HistoryCommit>> ReadAllAsync(string repositoryPath)
    {
        var commits = new List<HistoryCommit>();

        await foreach (var batch in new GitHistoryReader(repositoryPath).ReadAsync(100, 1000))
            commits.AddRange(batch);

        return commits;
    }
}
