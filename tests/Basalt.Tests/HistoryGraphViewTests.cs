using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Shell.Git;
using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// The commit graph of the Git History document, proved by rasterising it and
/// reading pixels, and its virtualisation proved by counting what it draws.
/// </summary>
public sealed class HistoryGraphViewTests
{
    private static HistoryCommit Commit(string sha, params string[] parents) => new(
        sha, parents, "Ada", DateTimeOffset.UnixEpoch, $"subject of {sha}", []);

    private static List<HistoryEntry> Entries(params HistoryCommit[] commits)
    {
        var layout = new HistoryLaneLayout();

        return commits.Select(commit => new HistoryEntry(commit, layout.Add(commit.Node))).ToList();
    }

    private static Window Show(Control content, double width = 700, double height = 200)
    {
        var window = new Window { Width = width, Height = height, Content = content };

        window.Show();
        Settle(window);

        return window;
    }

    private static void Settle(Window window)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>A merge of a mainline commit and a branch commit that both grew from one base.</summary>
    private static HistoryGraphView MergeGraph()
    {
        var view = new HistoryGraphView();

        view.SetEntries(Entries(
            Commit("m", "a", "b"),
            Commit("a", "base"),
            Commit("b", "base"),
            Commit("base")));

        return view;
    }

    private static int CentreY(HistoryGraphView view, int row) => (int)(view.RowTop(row) + HistoryGraphView.RowHeight / 2);

    private static PixelRect Around(double x, double y) => new((int)x - 1, (int)y - 1, 3, 3);

    [AvaloniaFact]
    public void DrawsTheMainlineStraightAndEachLaneInItsOwnColour()
    {
        var view = MergeGraph();
        var window = Show(view);

        try
        {
            var raster = Raster.Of(view);
            var rows = view.Entries.Select(e => e.Graph).ToList();
            var palette = view.Palette;

            var mainline = palette.LaneColour(rows[0].Colour);
            var branch = palette.LaneColour(rows[0].Below[1].Colour);

            Assert.NotEqual(mainline, branch);

            // The commit "a" is a solid dot in lane 0, in the mainline's colour.
            var dot = Around(HistoryGraphView.LaneCentreX(0), CentreY(view, 1));
            Assert.True(raster.Contains(dot, mainline, tolerance: 4), "the mainline dot is not in the mainline colour");

            // The same colour two rows down: the colour belongs to the lane, not to the row.
            Assert.True(
                raster.Contains(Around(HistoryGraphView.LaneCentreX(0), CentreY(view, 3) - 9), mainline, tolerance: 4),
                "the mainline line changed colour");

            // The branch line runs through the mainline commit's row, top to bottom,
            // or the branch's own line would look broken beside it.
            var branchX = HistoryGraphView.LaneCentreX(1);
            var top = view.RowTop(1);

            Assert.True(raster.Contains(Around(branchX, top + 2), branch, tolerance: 4), "no branch line at the top of the row");
            Assert.True(raster.Contains(Around(branchX, top + 22), branch, tolerance: 4), "no branch line at the bottom of the row");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ABranchBendsOutOfAMergeAlongACurveAndTheMergeDotIsHollow()
    {
        var view = MergeGraph();
        var window = Show(view);

        try
        {
            var raster = Raster.Of(view);
            var palette = view.Palette;
            var merge = view.Entries[0].Graph;
            var branch = palette.LaneColour(merge.Below[1].Colour);

            // The S-curve from the dot (lane 0) to the bottom of the row (lane 1) passes
            // through the middle of the two lanes, half way down the lower half. A
            // straight diagonal, or two vertical lines, would leave that point bare.
            var middleX = (HistoryGraphView.LaneCentreX(0) + HistoryGraphView.LaneCentreX(1)) / 2;
            var middleY = view.RowTop(0) + HistoryGraphView.RowHeight * 0.75;

            Assert.True(raster.Contains(Around(middleX, middleY), branch, tolerance: 6),
                "the branch does not bend through the middle of the two lanes");

            // The curve arrives vertically, so the line meets the row below without a
            // corner: two pixels above the bottom edge it is still in the branch's lane.
            Assert.True(
                raster.Contains(Around(HistoryGraphView.LaneCentreX(1), view.RowTop(0) + 22), branch, tolerance: 6),
                "the branch does not arrive at the bottom of the row in its own lane");

            // Three quarters of the way down the curve is at (29.5, 20.4) of the row;
            // a straight diagonal from the dot to the bottom passes 1.3 pixels beside it.
            var late = raster.At(
                (int)(HistoryGraphView.LaneCentreX(0) + 13.5),
                (int)(view.RowTop(0) + 20.4));

            Assert.True(Raster.Near(late, branch, 12), "the branch is not an S-curve");

            // A merge is a ring: the centre shows the list's background.
            var centre = raster.At((int)HistoryGraphView.LaneCentreX(0), CentreY(view, 0));

            Assert.True(Raster.Near(centre, palette.Background, 4), "the merge dot is not hollow");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheSelectedRowIsPaintedInTheSelectionColour()
    {
        var view = MergeGraph();
        var window = Show(view);

        try
        {
            view.Select(1);
            Settle(window);

            var raster = Raster.Of(view);
            var palette = view.Palette;

            // Left of the graph margin nothing else is drawn on a row.
            Assert.True(Raster.Near(raster.At(2, CentreY(view, 1)), palette.InactiveSelection, 4));
            Assert.True(Raster.Near(raster.At(2, CentreY(view, 2)), palette.Background, 4));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DrawsOnlyTheRowsInTheViewportOfAFiveThousandCommitHistory()
    {
        const int Count = 5000;

        var commits = Enumerable.Range(0, Count)
            .Select(number => Commit($"c{number}", number == Count - 1 ? [] : [$"c{number + 1}"]))
            .ToArray();

        var view = new HistoryGraphView();
        view.SetEntries(Entries(commits));

        var window = Show(view, height: 240);

        try
        {
            Raster.Of(view);

            var visible = (int)Math.Ceiling(view.Bounds.Height / HistoryGraphView.RowHeight);

            Assert.Equal(Count * HistoryGraphView.RowHeight, view.ExtentHeight);
            Assert.InRange(view.RenderedRowCount, 1, visible + 1);

            // Scrolled to the middle, still only the rows on screen.
            view.VerticalOffset = 2500 * HistoryGraphView.RowHeight;
            Raster.Of(view);

            Assert.Equal(2500, view.FirstVisibleRow);
            Assert.InRange(view.RenderedRowCount, 1, visible + 1);

            // Selecting the last commit scrolls it into view.
            view.Select(Count - 1);
            Raster.Of(view);

            Assert.True(view.VerticalOffset >= view.MaxOffset - 0.5);
            Assert.InRange(view.RenderedRowCount, 1, visible + 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ARealFiveThousandCommitRepositoryIsLoadedWholeAndStillDrawnOneScreenAtATime()
    {
        using var repository = GitTestRepository.Create();
        const int Count = 5000;

        var stream = new StringBuilder();

        for (var number = 1; number <= Count; number++)
        {
            var message = $"commit {number}";

            stream.Append("commit refs/heads/main\n");
            stream.Append($"mark :{number}\n");
            stream.Append($"committer Bulk <bulk@example.com> {1_700_000_000 + number} +0000\n");
            stream.Append($"data {message.Length}\n{message}\n");

            if (number > 1) stream.Append($"from :{number - 1}\n");

            stream.Append("M 644 inline f.txt\ndata 1\nx\n\n");
        }

        repository.RunWithInput(stream.ToString(), "fast-import", "--quiet");

        var view = new GitHistoryView(new GitHistoryReader(repository.Root));
        var window = Show(view, height: 500);

        try
        {
            var load = view.LoadAsync();

            for (var attempt = 0; attempt < 500 && !load.IsCompleted; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }

            await load;
            Settle(window);
            Raster.Of(view.Graph);

            Assert.Equal(Count, view.Entries.Count);
            Assert.Equal("commit 5000", view.Entries[0].Commit.Subject);
            Assert.True(view.Graph.RenderedRowCount > 0);
            Assert.True(view.Graph.RenderedRowCount < 40, $"drew {view.Graph.RenderedRowCount} rows");
            Assert.False(view.IsShowingEmptyState);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ARepositoryWithoutCommitsShowsTheEmptyState()
    {
        using var repository = GitTestRepository.Create();

        var view = new GitHistoryView(new GitHistoryReader(repository.Root));
        var window = Show(view);

        try
        {
            var load = view.LoadAsync();

            while (!load.IsCompleted)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }

            await load;

            Assert.True(view.IsShowingEmptyState);
        }
        finally
        {
            window.Close();
        }
    }
}
