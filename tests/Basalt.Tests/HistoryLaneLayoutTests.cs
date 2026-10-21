using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// The lane arithmetic of the Git History graph, on hand-made histories: no
/// repository, no control. Commits are given newest first, each before its
/// parents, as <c>git log --topo-order</c> writes them.
/// </summary>
public sealed class HistoryLaneLayoutTests
{
    private static HistoryNode Node(string sha, params string[] parents) => new(sha, parents);

    private static IReadOnlyList<HistoryGraphRow> Layout(params HistoryNode[] commits) =>
        HistoryLaneLayout.Build(commits);

    [Fact]
    public void AnEmptyHistoryHasNoRows()
    {
        Assert.Empty(Layout());
    }

    [Fact]
    public void ALinearHistoryStaysInOneLaneWithOneColour()
    {
        var rows = Layout(Node("c", "b"), Node("b", "a"), Node("a"));

        Assert.All(rows, row => Assert.Equal(0, row.Lane));
        Assert.All(rows, row => Assert.Equal(1, row.LaneCount));
        Assert.All(rows, row => Assert.Equal(rows[0].Colour, row.Colour));

        // The tip has nothing above it; the root has nothing below it.
        Assert.Empty(rows[0].Above);
        Assert.Equal([new LaneLink(0, 0, rows[0].Colour)], rows[0].Below);
        Assert.Equal([new LaneLink(0, 0, rows[0].Colour)], rows[1].Above);
        Assert.Empty(rows[2].Below);
        Assert.All(rows, row => Assert.Empty(row.Through));
    }

    [Fact]
    public void ABranchAndItsMergeUseTwoLanesAndTheBranchLaneIsFreedAtTheFork()
    {
        // m merges a2 (mainline) and b1 (branch); both descend from a1.
        var rows = Layout(
            Node("m", "a2", "b1"),
            Node("a2", "a1"),
            Node("b1", "a1"),
            Node("a1"));

        var merge = rows[0];

        Assert.Equal(0, merge.Lane);
        Assert.Equal(2, merge.Below.Count);
        Assert.Equal(new LaneLink(0, 0, merge.Colour), merge.Below[0]);
        Assert.Equal(0, merge.Below[1].FromLane);
        Assert.Equal(1, merge.Below[1].ToLane);

        // The merged-in branch is a different line, so a different colour.
        Assert.NotEqual(merge.Colour, merge.Below[1].Colour);

        // The mainline commit has the branch line running straight through it.
        var mainline = rows[1];
        Assert.Equal(0, mainline.Lane);
        Assert.Equal([new LaneLink(1, 1, merge.Below[1].Colour)], mainline.Through);

        // The branch commit sits in the branch lane and bends into the mainline,
        // which already waits for the fork point.
        var branch = rows[2];
        Assert.Equal(1, branch.Lane);
        Assert.Equal(merge.Below[1].Colour, branch.Colour);
        Assert.Equal([new LaneLink(1, 0, merge.Colour)], branch.Below);
        Assert.Equal([new LaneLink(0, 0, merge.Colour)], branch.Through);

        var fork = rows[3];
        Assert.Equal(0, fork.Lane);
        Assert.Equal(1, fork.LaneCount);
        Assert.Equal([new LaneLink(0, 0, merge.Colour)], fork.Above);
    }

    [Fact]
    public void AnOctopusMergeFansOutOneLanePerParentAndTheyJoinAgain()
    {
        var rows = Layout(
            Node("o", "p1", "p2", "p3", "p4"),
            Node("p1", "r"),
            Node("p2", "r"),
            Node("p3", "r"),
            Node("p4", "r"),
            Node("r"));

        var octopus = rows[0];

        Assert.Equal(4, octopus.Below.Count);
        Assert.Equal([0, 1, 2, 3], octopus.Below.Select(link => link.ToLane));
        Assert.Equal(4, octopus.Below.Select(link => link.Colour).Distinct().Count());
        Assert.Equal(4, octopus.LaneCount);

        // p2 to p4 each sit in their own lane and bend into lane 0, where r waits.
        Assert.Equal([1, 2, 3], rows.Skip(2).Take(3).Select(row => row.Lane));
        Assert.All(rows.Skip(2).Take(3), row => Assert.Equal(0, Assert.Single(row.Below).ToLane));

        Assert.Equal(0, rows[5].Lane);
        Assert.Equal(1, rows[5].LaneCount);
    }

    [Fact]
    public void ACrissCrossMergeBendsTheSecondMergeIntoTheLanesThatAlreadyWait()
    {
        // m1 merges (a1, b1) and m2 merges (b1, a1): both parents are shared.
        var rows = Layout(
            Node("m1", "a1", "b1"),
            Node("m2", "b1", "a1"),
            Node("a1", "c"),
            Node("b1", "c"),
            Node("c"));

        var first = rows[0];
        var second = rows[1];

        Assert.Equal(0, first.Lane);
        Assert.Equal(2, second.Lane);

        // m2 starts no new line: both of its parents are already waited for.
        Assert.Equal(1, second.Below[0].ToLane);
        Assert.Equal(0, second.Below[1].ToLane);
        Assert.Equal(first.Below[1].Colour, second.Below[0].Colour);
        Assert.Equal(first.Colour, second.Below[1].Colour);

        // Both original lines run through the row of the second merge.
        Assert.Equal([0, 1], second.Through.Select(link => link.FromLane));

        Assert.Equal(0, rows[2].Lane);
        Assert.Equal(1, rows[3].Lane);
        Assert.Equal(0, rows[4].Lane);
    }

    [Fact]
    public void ManyParallelBranchesEachKeepTheirOwnLaneAndColour()
    {
        const int Branches = 50;

        var commits = new List<HistoryNode>();

        for (var index = 0; index < Branches; index++)
            commits.Add(Node($"tip{index}", $"base{index}"));

        for (var index = 0; index < Branches; index++)
            commits.Add(Node($"base{index}", "root"));

        commits.Add(Node("root"));

        var rows = HistoryLaneLayout.Build(commits);

        Assert.Equal(Enumerable.Range(0, Branches), rows.Take(Branches).Select(row => row.Lane));
        Assert.Equal(Branches, rows.Take(Branches).Select(row => row.Colour).Distinct().Count());

        // While the tips are laid out, every lane before the current one is a line passing by.
        Assert.Equal(Branches - 1, rows[Branches - 1].Through.Count);

        // The base commits are in the lane their tip's line reserved.
        Assert.Equal(Enumerable.Range(0, Branches), rows.Skip(Branches).Take(Branches).Select(row => row.Lane));
        Assert.Equal(Branches, rows[Branches].Through.Count + 1);

        // All of them end in the root at lane 0.
        var root = rows[^1];
        Assert.Equal(0, root.Lane);
        Assert.Equal(Branches, rows.Max(row => row.LaneCount));
    }

    [Fact]
    public void ALaneFreedByAFinishedBranchIsReusedByTheNextOne()
    {
        // x ends its line (a root), so y, which starts after it, takes lane 1 again.
        var rows = Layout(
            Node("tip", "mid"),
            Node("side", "x"),
            Node("x"),
            Node("other", "y"),
            Node("y"),
            Node("mid"));

        Assert.Equal(1, rows[1].Lane);
        Assert.Equal(1, rows[2].Lane);
        Assert.Equal(1, rows[3].Lane);
        Assert.Equal(1, rows.Max(row => row.Lane));
    }

    [Fact]
    public void TheLaneAMergeBendsAwayFromIsNotGivenToItsOtherParent()
    {
        // "m" is a new tip whose first parent "a" is already waited for in lane 0,
        // so m's own line bends into lane 0 and ends. Its second parent "q" must
        // not start in m's lane: the bend and the new line would read as one.
        var rows = Layout(
            Node("x", "a"),
            Node("m", "a", "q"),
            Node("a"),
            Node("q"));

        var merge = rows[1];

        Assert.Equal(1, merge.Lane);
        Assert.Equal(2, merge.Below.Count);
        Assert.Equal(0, merge.Below[0].ToLane);
        Assert.Equal(2, merge.Below[1].ToLane);
        Assert.Equal(2, rows[3].Lane);
    }

    [Fact]
    public void EachRowContinuesTheLinesTheRowAboveLeftOffInAShuffledHistory()
    {
        var random = new Random(20240607);
        var commits = RandomHistory(random, 3000);

        var rows = HistoryLaneLayout.Build(commits);

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];

            Assert.All(row.Above, link => Assert.Equal(row.Lane, link.ToLane));
            Assert.All(row.Below, link => Assert.Equal(row.Lane, link.FromLane));
            Assert.DoesNotContain(row.Through, link => link.FromLane == row.Lane);

            if (index == rows.Count - 1) break;

            // What leaves the bottom of this row is exactly what enters the top of the next.
            var leaving = row.Through
                .Select(link => (link.FromLane, link.Colour))
                .Concat(row.Below.Select(link => (link.ToLane, link.Colour)))
                .ToHashSet();

            var next = rows[index + 1];

            var entering = next.Through
                .Select(link => (link.FromLane, link.Colour))
                .Concat(next.Above.Select(link => (link.FromLane, link.Colour)))
                .ToHashSet();

            Assert.True(
                leaving.SetEquals(entering),
                $"rows {index} and {index + 1} do not meet: leaving {string.Join(",", leaving)} entering {string.Join(",", entering)}");
        }
    }

    [Fact]
    public void ThousandsOfCommitsAreLaidOutQuickly()
    {
        var commits = RandomHistory(new Random(7), 50_000);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rows = HistoryLaneLayout.Build(commits);
        clock.Stop();

        Assert.Equal(50_000, rows.Count);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    /// <summary>
    /// A random acyclic history in topological order: each commit's parents are
    /// drawn from the few commits after it, with now and then a merge.
    /// </summary>
    private static List<HistoryNode> RandomHistory(Random random, int count)
    {
        var commits = new List<HistoryNode>(count);

        for (var index = 0; index < count; index++)
        {
            var parents = new List<string>();

            if (index < count - 1)
            {
                parents.Add($"c{Math.Min(count - 1, index + 1 + random.Next(0, 4))}");

                if (random.Next(0, 5) == 0)
                {
                    var second = $"c{Math.Min(count - 1, index + 1 + random.Next(0, 12))}";

                    if (!parents.Contains(second)) parents.Add(second);
                }
            }

            commits.Add(new HistoryNode($"c{index}", parents));
        }

        return commits;
    }
}
