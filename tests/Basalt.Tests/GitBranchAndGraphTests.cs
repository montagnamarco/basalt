using System.Diagnostics;
using Basalt.Core.Services;
using Basalt.Workspace;
using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// Branches, and the history graph drawn from them.
///
/// The repository is built by running git, so the parsing is checked against
/// git's real output rather than against a sample that could drift from it.
/// </summary>
public sealed class GitBranchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-git-branch", Guid.NewGuid().ToString("N"));

    private readonly GitSourceControlService _git;

    public GitBranchTests()
    {
        Directory.CreateDirectory(_root);

        Run("init", "-b", "main");
        Run("config", "user.email", "test@example.com");
        Run("config", "user.name", "Test");

        _git = new GitSourceControlService(_root);
    }

    private void Run(params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        Process.Start(info)!.WaitForExit();
    }

    private void Commit(string fileName, string content, string message)
    {
        File.WriteAllText(Path.Combine(_root, fileName), content);
        Run("add", "-A");
        Run("commit", "-m", message);
    }

    [Fact]
    public async Task ListsTheBranchAndMarksTheCurrentOne()
    {
        Commit("A.vb", "Module A", "first");
        Run("branch", "feature");

        var branches = await _git.GetBranchesAsync();

        Assert.Equal(2, branches.Count);
        Assert.True(branches.Single(b => b.Name == "main").IsCurrent);
        Assert.False(branches.Single(b => b.Name == "feature").IsCurrent);
    }

    [Fact]
    public async Task DoesNotMistakeASlashInANameForARemote()
    {
        // "feature/login" is local; only a name whose first segment is a
        // configured remote is a remote branch.
        Commit("A.vb", "Module A", "first");
        Run("branch", "feature/login");

        var branches = await _git.GetBranchesAsync();

        Assert.False(branches.Single(b => b.Name == "feature/login").IsRemote);
    }

    [Fact]
    public async Task CreatesABranchAndSwitchesToIt()
    {
        Commit("A.vb", "Module A", "first");

        await _git.CreateBranchAsync("work");

        Assert.Equal("work", await _git.GetCurrentBranchAsync());
    }

    [Fact]
    public async Task CreatesABranchWithoutLeavingTheCurrentOne()
    {
        Commit("A.vb", "Module A", "first");

        await _git.CreateBranchAsync("later", checkout: false);

        Assert.Equal("main", await _git.GetCurrentBranchAsync());
        Assert.Contains(await _git.GetBranchesAsync(), b => b.Name == "later");
    }

    [Fact]
    public async Task SwitchesBetweenBranches()
    {
        Commit("A.vb", "Module A", "first");
        Run("branch", "other");

        await _git.CheckoutAsync("other");

        Assert.Equal("other", await _git.GetCurrentBranchAsync());
    }

    [Fact]
    public async Task DeletesABranch()
    {
        Commit("A.vb", "Module A", "first");
        Run("branch", "spare");

        await _git.DeleteBranchAsync("spare");

        Assert.DoesNotContain(await _git.GetBranchesAsync(), b => b.Name == "spare");
    }

    [Fact]
    public async Task ExplainsWhyABranchCouldNotBeDeleted()
    {
        Commit("A.vb", "Module A", "first");

        // Deleting the branch you are on is refused, and the reason should
        // reach the user rather than being swallowed.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _git.DeleteBranchAsync("main"));

        Assert.NotEmpty(error.Message);
        Assert.DoesNotContain("The git command failed", error.Message);
    }

    [Fact]
    public async Task MergesABranchBackIn()
    {
        Commit("A.vb", "Module A", "first");

        await _git.CreateBranchAsync("side");
        Commit("B.vb", "Module B", "on the side");

        await _git.CheckoutAsync("main");
        await _git.MergeAsync("side");

        Assert.True(File.Exists(Path.Combine(_root, "B.vb")));
    }

    [Fact]
    public async Task ThrowsAwayLocalChangesToAFile()
    {
        Commit("A.vb", "original", "first");

        await File.WriteAllTextAsync(Path.Combine(_root, "A.vb"), "changed");

        await _git.DiscardChangesAsync(["A.vb"]);

        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_root, "A.vb")));
    }

    [Fact]
    public async Task ThrowsAwayAChangeThatWasAlreadyStaged()
    {
        Commit("A.vb", "original", "first");

        await File.WriteAllTextAsync(Path.Combine(_root, "A.vb"), "changed");
        Run("add", "A.vb");

        await _git.DiscardChangesAsync(["A.vb"]);

        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_root, "A.vb")));
        Assert.Empty(await _git.GetStatusAsync());
    }

    [Fact]
    public async Task DiscardsABrandNewFileNobodyHasStagedYet()
    {
        // No commit has ever seen this file, so "restore" - which replays
        // what HEAD or the index already has - has nothing to replay it to.
        // The menu offers Discard on it all the same, and the user's intent
        // is the same as Visual Studio's Delete on an untracked file: throw
        // the new file away.
        Commit("A.vb", "one", "first");

        var newFile = Path.Combine(_root, "New.vb");
        await File.WriteAllTextAsync(newFile, "Module New\nEnd Module");

        await _git.DiscardChangesAsync(["New.vb"]);

        Assert.False(File.Exists(newFile));
    }

    [Fact]
    public async Task DiscardsABrandNewFolderAndOnlyThatFolder()
    {
        // git status shows a new folder as one "?? Forms/" entry. With that folder named as the
        // pathspec, clean removes it without -d; this keeps it so, and keeps the rest untouched.
        Commit("A.vb", "one", "first");
        var folder = Path.Combine(_root, "Forms");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Form1.vb"), "Public Class Form1\nEnd Class");
        var bystander = Path.Combine(_root, "Other.vb");
        await File.WriteAllTextAsync(bystander, "Module Other\nEnd Module");

        await _git.DiscardChangesAsync(["Forms/"]);

        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(bystander), "Discard on one folder removed another untracked file.");
    }

    [Fact]
    public async Task ReadsTheParentsOfEachCommit()
    {
        Commit("A.vb", "one", "first");
        Commit("A.vb", "two", "second");

        var log = await GitHistoryTesting.ReadAllAsync(_root);

        Assert.Empty(log.Single(c => c.Subject == "first").Parents);
        Assert.Single(log.Single(c => c.Subject == "second").Parents);
    }

    [Fact]
    public async Task RecognisesAMergeCommit()
    {
        Commit("A.vb", "one", "first");

        await _git.CreateBranchAsync("side");
        Commit("B.vb", "side work", "on the side");

        await _git.CheckoutAsync("main");
        Commit("C.vb", "main work", "on main");

        // Divergent histories force a real merge commit rather than a fast-forward.
        Run("merge", "side", "-m", "merged");

        var log = await GitHistoryTesting.ReadAllAsync(_root);
        var merge = log.Single(c => c.Subject == "merged");

        Assert.Equal(2, merge.Parents.Count);
    }

    [Fact]
    public async Task ReportsWhichBranchesPointAtACommit()
    {
        Commit("A.vb", "one", "first");

        var log = await GitHistoryTesting.ReadAllAsync(_root);

        Assert.Contains(log[0].Refs, r => r == new HistoryRef("main", HistoryRefKind.LocalBranch, IsHead: true));
    }

    [Fact]
    public async Task IncludesCommitsFromOtherBranches()
    {
        // A graph of the current branch alone would hide the branching it
        // exists to show.
        Commit("A.vb", "one", "first");

        await _git.CreateBranchAsync("side");
        Commit("B.vb", "side work", "only on the side");

        await _git.CheckoutAsync("main");

        Assert.Contains(await GitHistoryTesting.ReadAllAsync(_root), c => c.Subject == "only on the side");
    }

    [Fact]
    public async Task SeparatesTheSubjectFromTheRestOfTheMessage()
    {
        Commit("A.vb", "one", "a subject\n\nand the body that follows it");

        var log = await GitHistoryTesting.ReadAllAsync(_root);

        Assert.Equal("a subject", log[0].Subject);
    }

    [Fact]
    public async Task ReplacesTheLastCommitWhenAmending()
    {
        Commit("A.vb", "one", "frist");

        await _git.CommitAsync("first", amend: true);

        var log = await GitHistoryTesting.ReadAllAsync(_root);

        // Amending replaces rather than adds: the typo should be gone, not
        // sitting in the history above the correction.
        Assert.Single(log);
        Assert.Equal("first", log[0].Subject);
    }

    [Fact]
    public async Task IncludesAForgottenFileWhenAmending()
    {
        Commit("A.vb", "one", "first");

        await File.WriteAllTextAsync(Path.Combine(_root, "B.vb"), "two");
        Run("add", "B.vb");

        await _git.CommitAsync("first", amend: true);

        Assert.Single(await GitHistoryTesting.ReadAllAsync(_root));
        Assert.Empty(await _git.GetStatusAsync());
    }

    [Fact]
    public async Task ReadsTheMessageOfTheLastCommit()
    {
        Commit("A.vb", "one", "a message");

        Assert.Equal("a message", await _git.GetLastCommitMessageAsync());
    }

    [Fact]
    public async Task HasNoLastMessageInAnEmptyRepository()
    {
        // Nothing to amend before the first commit.
        Assert.Null(await _git.GetLastCommitMessageAsync());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
