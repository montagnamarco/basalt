using System.Text;
using Basalt.Core.Services;
using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// The history reader against real repositories made with git in the temp
/// folder, and its parsers on hand-made lines.
/// </summary>
public sealed class GitHistoryReaderTests
{
    private static Task<List<HistoryCommit>> ReadAllAsync(GitTestRepository repository) =>
        GitHistoryTesting.ReadAllAsync(repository.Root);

    /// <summary>main: a, b, merge; feature: f1 (from a), tagged v1; a remote branch at b.</summary>
    private static GitTestRepository TwoBranchesAndAMerge(out string featureTip)
    {
        var repository = GitTestRepository.Create();

        repository.Commit("a.txt", "a", "a");
        repository.Run("branch", "feature");
        repository.Commit("b.txt", "b", "b");

        repository.Run("checkout", "-q", "feature");
        featureTip = repository.Commit("f1.txt", "f1", "f1");
        repository.Run("tag", "v1");

        repository.Run("checkout", "-q", "main");
        repository.Run("merge", "--no-ff", "-q", "-m", "merge feature", "feature");

        return repository;
    }

    [Fact]
    public async Task ReadsEveryCommitOfEveryBranchChildrenBeforeParents()
    {
        using var repository = TwoBranchesAndAMerge(out _);

        // A branch that is not merged is part of "all commits" too.
        repository.Run("checkout", "-q", "-b", "unmerged", "feature");
        repository.Commit("u.txt", "u", "only on unmerged");
        repository.Run("checkout", "-q", "main");

        var commits = await ReadAllAsync(repository);

        Assert.Equal(
            new HashSet<string> { "a", "b", "f1", "merge feature", "only on unmerged" },
            commits.Select(c => c.Subject).ToHashSet());

        var position = commits.Select((commit, index) => (commit.Sha, index)).ToDictionary(p => p.Sha, p => p.index);

        foreach (var commit in commits)
        {
            foreach (var parent in commit.Parents)
                Assert.True(position[commit.Sha] < position[parent], $"{commit.Subject} must come before its parent");
        }

        var merge = commits.Single(c => c.Subject == "merge feature");

        Assert.Equal(2, merge.Parents.Count);
        Assert.Equal("Basalt Test", merge.Author);
        Assert.Empty(commits.Single(c => c.Subject == "a").Parents);
    }

    [Fact]
    public async Task ARealMergeIsLaidOutAsTwoLanesThatJoinAgainAtTheirCommonAncestor()
    {
        using var repository = TwoBranchesAndAMerge(out _);

        var commits = await ReadAllAsync(repository);
        var rows = HistoryLaneLayout.Build(commits.Select(c => c.Node));
        var byName = commits.Zip(rows).ToDictionary(pair => pair.First.Subject, pair => pair.Second);

        // The merge is on the mainline and sends one line out to the branch's lane.
        var merge = byName["merge feature"];

        Assert.Equal(0, merge.Lane);
        Assert.Equal(2, merge.Below.Count);
        Assert.Contains(merge.Below, link => link.ToLane == 1);

        // The feature commit is on the branch's lane.
        Assert.Equal(1, byName["f1"].Lane);

        // Git decides which of the two commits that follow comes first. Whichever
        // is second bends its line into the lane the common ancestor waits in.
        var bends = new[] { byName["f1"], byName["b"] }
            .SelectMany(row => row.Below)
            .Where(link => link.FromLane != link.ToLane)
            .ToList();

        var bend = Assert.Single(bends);

        Assert.Equal(bend.ToLane, byName["a"].Lane);
        Assert.Single(byName["a"].Above);
    }

    /// <summary>
    /// The shape of a real session: a branch merged back with a merge commit,
    /// then a second branch forked after the merge and never closed.
    /// </summary>
    [Fact]
    public async Task ABranchForkedAfterAMergeIsLaidOutInTheLanesTheMergeFreed()
    {
        using var repository = GitTestRepository.Create();

        repository.Commit("Root.vb", "root", "Root");
        repository.Commit("Base.vb", "base", "Base");

        repository.Run("branch", "feature");
        repository.Run("checkout", "-q", "feature");
        repository.Commit("Feature.vb", "feature", "FeatureWork");

        repository.Run("checkout", "-q", "main");
        repository.Commit("MainWork.vb", "main work", "MainWork");
        repository.Run("merge", "feature", "-q", "-m", "MergeFeature", "--no-ff");
        repository.Commit("MainWork2.vb", "main work 2", "MainWork2");

        repository.Run("branch", "second");
        repository.Run("checkout", "-q", "second");
        repository.Commit("SecondWork.vb", "second work", "SecondWork");

        repository.Run("checkout", "-q", "main");
        repository.Commit("MainWork3.vb", "main work 3", "MainWork3");

        var commits = await ReadAllAsync(repository);

        // The merged branch's commit comes before the mainline's own: git finishes a
        // branch it has started before it goes back.
        Assert.Equal(
            ["MainWork3", "SecondWork", "MainWork2", "MergeFeature", "FeatureWork", "MainWork", "Base", "Root"],
            commits.Select(c => c.Subject));

        var rows = HistoryLaneLayout.Build(commits.Select(c => c.Node));
        var byName = commits.Zip(rows).ToDictionary(pair => pair.First.Subject, pair => pair.Second);

        // Both children of MainWork2 start a line of their own: neither has a
        // line arriving from above.
        Assert.Equal(0, byName["MainWork3"].Lane);
        Assert.Equal(1, byName["SecondWork"].Lane);
        Assert.Empty(byName["MainWork3"].Above);
        Assert.Empty(byName["SecondWork"].Above);

        // The second lane bends back into the first at their shared parent and
        // ends there: nothing runs in it below.
        Assert.Equal(0, byName["MainWork2"].Lane);
        Assert.DoesNotContain(byName["MainWork2"].Below, link => link.FromLane == 1 || link.ToLane == 1);
        Assert.Equal(1, byName["MainWork2"].LaneCount);

        // The merge sends one line straight down and one to the lane the second
        // branch has just freed.
        var merge = byName["MergeFeature"];

        Assert.Equal(0, merge.Lane);
        Assert.Contains(merge.Below, link => link.FromLane == 0 && link.ToLane == 0);
        Assert.Contains(merge.Below, link => link.FromLane == 0 && link.ToLane == 1);

        // The feature commit continues what the merge left waiting in lane 1.
        Assert.Equal(1, byName["FeatureWork"].Lane);
        Assert.Single(byName["FeatureWork"].Above);

        // The feature line runs straight through the mainline commit that
        // follows, or it would break there, and the mainline bends into it.
        Assert.Equal(0, byName["MainWork"].Lane);
        Assert.Contains(byName["MainWork"].Through, link => link.FromLane == 1 && link.ToLane == 1);
        Assert.Contains(byName["MainWork"].Below, link => link.FromLane == 0 && link.ToLane == 1);

        // Both lines meet at Base, and the history ends in the lane they share.
        Assert.Equal(1, byName["Base"].Lane);
        Assert.Single(byName["Base"].Above);
        Assert.Equal(1, byName["Root"].Lane);
        Assert.Empty(byName["Root"].Below);
    }

    [Fact]
    public async Task LabelsBranchesTagsRemotesAndTheCheckedOutBranch()
    {
        using var repository = TwoBranchesAndAMerge(out var featureTip);
        var mainTip = repository.Run("rev-parse", "main").Trim();

        repository.Run("update-ref", "refs/remotes/origin/main", mainTip);
        repository.Run("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");

        var commits = await ReadAllAsync(repository);

        var tip = commits.Single(c => c.Sha == mainTip);

        Assert.Contains(tip.Refs, r => r == new HistoryRef("main", HistoryRefKind.LocalBranch, IsHead: true));
        Assert.Contains(tip.Refs, r => r == new HistoryRef("origin/main", HistoryRefKind.RemoteBranch, IsHead: false));
        Assert.DoesNotContain(tip.Refs, r => r.Name.Contains("origin/HEAD"));

        var feature = commits.Single(c => c.Sha == featureTip);

        Assert.Contains(feature.Refs, r => r == new HistoryRef("feature", HistoryRefKind.LocalBranch, IsHead: false));
        Assert.Contains(feature.Refs, r => r == new HistoryRef("v1", HistoryRefKind.Tag, IsHead: false));
    }

    [Fact]
    public async Task ADetachedHeadIsLabelledAsHeadAndNoBranchIsMarkedCurrent()
    {
        using var repository = GitTestRepository.Create();

        repository.Commit("a.txt", "a", "a");
        var second = repository.Commit("b.txt", "b", "b");

        repository.Run("checkout", "-q", "--detach", "HEAD~1");

        var commits = await ReadAllAsync(repository);

        var first = commits.Single(c => c.Subject == "a");

        Assert.Contains(first.Refs, r => r == new HistoryRef("HEAD", HistoryRefKind.Other, IsHead: true));
        Assert.DoesNotContain(commits.Single(c => c.Sha == second).Refs, r => r.IsHead);
    }

    [Fact]
    public async Task AFewThousandCommitsAreReadInBatchesWithoutLosingOrRepeatingOne()
    {
        using var repository = GitTestRepository.Create();
        const int Count = 3000;

        var stream = new StringBuilder();

        for (var number = 1; number <= Count; number++)
        {
            var message = $"commit {number}";

            stream.Append("commit refs/heads/main\n");
            stream.Append($"mark :{number}\n");
            stream.Append($"committer Bulk <bulk@example.com> {1_700_000_000 + number} +0000\n");
            stream.Append($"data {message.Length}\n{message}\n");

            if (number > 1) stream.Append($"from :{number - 1}\n");

            stream.Append($"M 644 inline f.txt\ndata {number.ToString().Length}\n{number}\n\n");
        }

        // A second branch from the middle, so the log is not a straight line.
        stream.Append("commit refs/heads/side\nmark :9001\n");
        stream.Append("committer Bulk <bulk@example.com> 1800000000 +0000\n");
        stream.Append("data 9\nside work\nfrom :1500\n\n");

        repository.RunWithInput(stream.ToString(), "fast-import", "--quiet");

        var batchSizes = new List<int>();
        var commits = new List<HistoryCommit>();

        await foreach (var batch in new GitHistoryReader(repository.Root).ReadAsync(100, 1000))
        {
            batchSizes.Add(batch.Count);
            commits.AddRange(batch);
        }

        Assert.Equal(Count + 1, commits.Count);
        Assert.Equal(commits.Count, commits.Select(c => c.Sha).Distinct().Count());

        // A small first batch lets the list paint at once, larger ones follow.
        Assert.Equal(100, batchSizes[0]);
        Assert.All(batchSizes.Skip(1).SkipLast(1), size => Assert.Equal(1000, size));

        // Laid out, every row knows its lane and none is lost.
        var rows = HistoryLaneLayout.Build(commits.Select(c => c.Node));

        Assert.Equal(commits.Count, rows.Count);
    }

    [Fact]
    public async Task ASubjectWithUnicodeQuotesAndSeparatorLookalikesComesBackIntact()
    {
        using var repository = GitTestRepository.Create();

        const string Subject = "feat: 日本語 ✓ café | \"quoted\" \t tab, tag: x -> y";

        repository.Commit("a.txt", "a", Subject);

        var commit = Assert.Single(await ReadAllAsync(repository));

        Assert.Equal(Subject, commit.Subject);
    }

    [Fact]
    public void ParsesALineWhoseSubjectContainsTheFieldSeparator()
    {
        var line = string.Join(
            '\u001f', "abc123", "", "Author", "2024-05-06T07:08:09+02:00", "", "left\u001fright");

        var commit = GitHistoryReader.ParseLine(line)!;

        Assert.Equal("left\u001fright", commit.Subject);
    }

    [Fact]
    public void ParsesARootCommitWithNoParentsAndNoRefs()
    {
        var line = string.Join(
            '\u001f', "abc123", "", "Ada", "2024-05-06T07:08:09+02:00", "", "first");

        var commit = GitHistoryReader.ParseLine(line)!;

        Assert.Empty(commit.Parents);
        Assert.Empty(commit.Refs);
        Assert.Equal(TimeSpan.FromHours(2), commit.When.Offset);
        Assert.Equal("abc123", commit.ShortSha);
    }

    [Fact]
    public void ParsesAMergeWithTwoParents()
    {
        var line = string.Join(
            '\u001f', "m", "p1 p2", "Ada", "2024-05-06T07:08:09+00:00", "", "merge");

        Assert.Equal(["p1", "p2"], GitHistoryReader.ParseLine(line)!.Parents);
    }

    [Theory]
    [InlineData("")]
    [InlineData("just text")]
    [InlineData("sha\u001fparents\u001fauthor")]
    [InlineData("\u001f\u001fAda\u001f2024-05-06T07:08:09+00:00\u001f\u001fno sha")]
    [InlineData("sha\u001f\u001fAda\u001fnot a date\u001f\u001fsubject")]
    public void SkipsLinesThatAreNotCommits(string line)
    {
        Assert.Null(GitHistoryReader.ParseLine(line));
    }

    [Fact]
    public void ClassifiesRefsByTheirFullNames()
    {
        var refs = GitHistoryReader.ParseRefs(
            "HEAD -> refs/heads/feature/login, tag: refs/tags/v2.0, refs/remotes/origin/feature/login, "
            + "refs/remotes/origin/HEAD, refs/stash");

        Assert.Equal(
            [
                new HistoryRef("feature/login", HistoryRefKind.LocalBranch, IsHead: true),
                new HistoryRef("v2.0", HistoryRefKind.Tag, IsHead: false),
                new HistoryRef("origin/feature/login", HistoryRefKind.RemoteBranch, IsHead: false),
                new HistoryRef("stash", HistoryRefKind.Other, IsHead: false)
            ],
            refs);
    }

    [Fact]
    public async Task ListsTheFilesOfACommitWithRenamesAndNamesWithSpaces()
    {
        using var repository = GitTestRepository.Create();

        var root = repository.Commit("old name.txt", "same content\nmore\nlines\nhere\n", "root");
        repository.Run("mv", "old name.txt", "new name.txt");
        repository.Commit("added file.txt", "x", "rename and add");

        var reader = new GitHistoryReader(repository.Root);
        var commits = await ReadAllAsync(repository);

        var rootFiles = await reader.GetFilesAsync(commits.Single(c => c.Sha == root));
        var rootFile = Assert.Single(rootFiles);

        Assert.Equal(new CommitFileChange("old name.txt", FileChangeKind.Added), rootFile);

        var files = await reader.GetFilesAsync(commits.Single(c => c.Subject == "rename and add"));

        Assert.Contains(new CommitFileChange("added file.txt", FileChangeKind.Added), files);
        Assert.Contains(new CommitFileChange("new name.txt", FileChangeKind.Renamed, "old name.txt"), files);
    }

    [Fact]
    public async Task TheDiffOfOneFileInACommitHoldsThatFileOnly()
    {
        using var repository = GitTestRepository.Create();

        repository.Commit("a.txt", "one\n", "first");
        repository.Commit("a.txt", "two\n", "second");
        repository.Run("config", "diff.noprefix", "false");

        var reader = new GitHistoryReader(repository.Root);
        var commits = await ReadAllAsync(repository);
        var second = commits.Single(c => c.Subject == "second");

        var secondFiles = await reader.GetFilesAsync(second);

        Assert.Equal(new CommitFileChange("a.txt", FileChangeKind.Modified), Assert.Single(secondFiles));

        var diff = await reader.GetFileDiffAsync(second, new CommitFileChange("a.txt", FileChangeKind.Modified));

        Assert.Contains("-one", diff);
        Assert.Contains("+two", diff);

        var rootDiff = await reader.GetFileDiffAsync(
            commits.Single(c => c.Subject == "first"), new CommitFileChange("a.txt", FileChangeKind.Added));

        Assert.Contains("+one", rootDiff);
    }

    [Fact]
    public async Task TheSignatureChangesWhenABranchATagOrHeadMovesAndOnlyThen()
    {
        using var repository = GitTestRepository.Create();

        repository.Commit("a.txt", "a", "a");

        var reader = new GitHistoryReader(repository.Root);
        var before = await reader.GetSignatureAsync();

        Assert.Equal(before, await reader.GetSignatureAsync());

        // An edit that is not committed moves nothing the history shows.
        File.WriteAllText(Path.Combine(repository.Root, "a.txt"), "edited");
        Assert.Equal(before, await reader.GetSignatureAsync());

        repository.Run("tag", "v1");
        var tagged = await reader.GetSignatureAsync();
        Assert.NotEqual(before, tagged);

        repository.Run("checkout", "-q", "-b", "other");
        var switched = await reader.GetSignatureAsync();
        Assert.NotEqual(tagged, switched);

        repository.Commit("b.txt", "b", "b");
        Assert.NotEqual(switched, await reader.GetSignatureAsync());
    }

    [Fact]
    public async Task ARepositoryWithoutACommitHasNoHistoryAndASignatureAllTheSame()
    {
        using var repository = GitTestRepository.Create();

        var reader = new GitHistoryReader(repository.Root);

        Assert.Empty(await ReadAllAsync(repository));
        Assert.Equal(await reader.GetSignatureAsync(), await reader.GetSignatureAsync());
    }

    // ------------------------------------------------------------------
    // A git that fails is an error, not an empty answer.
    // Reintroduced once (exit codes ignored again): each of these returned
    // an empty list or an empty diff.
    // ------------------------------------------------------------------
    [Fact]
    public async Task ReadingAFolderThatIsNotARepositoryFailsWithWhatGitSaid()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-not-a-repository-").FullName;

        try
        {
            var reader = new GitHistoryReader(folder);

            var read = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var batch in reader.ReadAsync(100, 1000))
                    Assert.NotEmpty(batch);
            });

            Assert.Contains("not a git repository", read.Message, StringComparison.OrdinalIgnoreCase);

            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetSignatureAsync());

            var commit = new HistoryCommit("0123456789abcdef0123456789abcdef01234567", [], "Ada", DateTimeOffset.UnixEpoch, "x", []);

            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetFilesAsync(commit));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task TheDiffOfACommitThatDoesNotExistFailsInsteadOfBeingEmpty()
    {
        using var repository = GitTestRepository.Create();
        repository.Commit("a.txt", "a", "a");
        repository.Commit("a.txt", "b", "b");

        var reader = new GitHistoryReader(repository.Root);
        var commits = await ReadAllAsync(repository);

        var missing = commits[0] with { Sha = "0123456789abcdef0123456789abcdef01234567" };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.GetFileDiffAsync(missing, new CommitFileChange("a.txt", FileChangeKind.Modified)));

        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
    }
}
