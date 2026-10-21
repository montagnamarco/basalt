namespace Basalt.Workspace.SourceControl;

/// <summary>A commit as the lane layout sees it: its id and the ids it descends from.</summary>
public readonly record struct HistoryNode(string Sha, IReadOnlyList<string> Parents);

/// <summary>
/// A line of the graph that crosses half a row.
/// </summary>
/// <param name="FromLane">The lane where the line starts, at the top or the dot.</param>
/// <param name="ToLane">The lane where the line ends, at the dot or the bottom.</param>
/// <param name="Colour">
/// Which line of descent this is. The number only keeps the line one colour
/// along its whole length; the control maps it to a palette.
/// </param>
public readonly record struct LaneLink(int FromLane, int ToLane, int Colour);

/// <summary>
/// Where one commit sits in the graph and which lines cross its row.
/// </summary>
/// <param name="Lane">The column of the commit's dot.</param>
/// <param name="Colour">The colour of the commit's own line of descent.</param>
/// <param name="Above">
/// The line that comes from the row above and meets the dot, if a child left
/// one waiting for this commit: empty for a branch tip.
/// </param>
/// <param name="Below">
/// Lines that leave the dot for the row below, one per parent. A line whose
/// lane differs from <paramref name="Lane"/> bends sideways.
/// </param>
/// <param name="Through">Lines of other commits that run straight through this row.</param>
/// <param name="LaneCount">How many lanes this row touches, for sizing the graph column.</param>
public sealed record HistoryGraphRow(
    int Lane,
    int Colour,
    IReadOnlyList<LaneLink> Above,
    IReadOnlyList<LaneLink> Below,
    IReadOnlyList<LaneLink> Through,
    int LaneCount);

/// <summary>
/// Arranges commits into lanes, newest first, so the history can be drawn the
/// way GitKraken and SourceTree draw it.
/// </summary>
/// <remarks>
/// The walk keeps one reservation per lane: the commit that lane is waiting
/// to draw next, and the colour of the line leading to it. A commit takes the
/// lane that was waiting for it. Its first parent inherits the lane and the
/// colour, so the mainline stays one straight line; every further parent of a
/// merge gets a lane of its own and a new colour, or bends into the lane that
/// already waits for it, which is what a branch point, a criss-cross merge and
/// an octopus need. A sha is never reserved in two lanes at once.
///
/// The lane a commit leaves when its first parent is waited for elsewhere is
/// not given to one of its other parents: the line bending away and the line
/// starting there would read as one line with a kink.
///
/// The class takes ids and parents only, in an order where a commit comes
/// before its parents (git's --topo-order), so it needs no repository to be
/// tested and can be fed in batches while git is still writing.
/// </remarks>
public sealed class HistoryLaneLayout
{
    private sealed record Reservation(string Sha, int Colour);

    private readonly List<Reservation?> _lanes = [];
    private int _nextColour;

    /// <summary>Lays out a whole list in one call.</summary>
    public static IReadOnlyList<HistoryGraphRow> Build(IEnumerable<HistoryNode> commits)
    {
        var layout = new HistoryLaneLayout();
        var rows = new List<HistoryGraphRow>();

        foreach (var commit in commits)
            rows.Add(layout.Add(commit));

        return rows;
    }

    /// <summary>Places the next commit, which must come after every commit that has it as a parent.</summary>
    public HistoryGraphRow Add(HistoryNode commit)
    {
        var waiting = LaneHolding(commit.Sha);
        var lane = waiting >= 0 ? waiting : FirstFreeLane();
        var colour = waiting >= 0 ? _lanes[lane]!.Colour : _nextColour++;

        // Taken before anything is changed: the free lanes a new line may claim
        // in this row, which never include the commit's own.
        var claimable = FreeLanes();
        claimable.Remove(lane);

        var above = new List<LaneLink>();

        if (waiting >= 0) above.Add(new LaneLink(waiting, lane, colour));

        var through = new List<LaneLink>();

        for (var other = 0; other < _lanes.Count; other++)
        {
            if (other == lane || _lanes[other] is not { } reservation) continue;

            through.Add(new LaneLink(other, other, reservation.Colour));
        }

        if (waiting >= 0) _lanes[waiting] = null;

        var below = ContinueToParents(commit.Parents, lane, colour, claimable);

        TrimEmptyLanesOnTheRight();

        return new HistoryGraphRow(
            lane, colour, above, below, through, CountLanes(lane, above, below, through));
    }

    private int FirstFreeLane()
    {
        for (var index = 0; index < _lanes.Count; index++)
        {
            if (_lanes[index] is null) return index;
        }

        _lanes.Add(null);

        return _lanes.Count - 1;
    }

    private List<int> FreeLanes()
    {
        var free = new List<int>();

        for (var index = 0; index < _lanes.Count; index++)
        {
            if (_lanes[index] is null) free.Add(index);
        }

        return free;
    }

    private int LaneHolding(string sha)
    {
        for (var index = 0; index < _lanes.Count; index++)
        {
            if (_lanes[index] is { } reservation
                && string.Equals(reservation.Sha, sha, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Reserves a lane for each parent and returns the lines that leave the dot.</summary>
    private List<LaneLink> ContinueToParents(
        IReadOnlyList<string> parents, int lane, int colour, List<int> claimable)
    {
        var below = new List<LaneLink>();

        // A root commit ends its line: the lane is free again for the next row.
        if (parents.Count == 0)
        {
            ReleaseIfPresent(lane);
            return below;
        }

        var firstParentLane = LaneHolding(parents[0]);

        if (firstParentLane >= 0)
        {
            // Another line already waits for this parent (two branches grew from
            // it): this line bends into that one instead of running beside it.
            below.Add(new LaneLink(lane, firstParentLane, _lanes[firstParentLane]!.Colour));
            ReleaseIfPresent(lane);
        }
        else
        {
            Reserve(lane, new Reservation(parents[0], colour));
            below.Add(new LaneLink(lane, lane, colour));
        }

        for (var index = 1; index < parents.Count; index++)
        {
            var existing = LaneHolding(parents[index]);

            if (existing >= 0)
            {
                below.Add(new LaneLink(lane, existing, _lanes[existing]!.Colour));
                continue;
            }

            var target = ClaimLane(claimable);
            var parentColour = _nextColour++;

            Reserve(target, new Reservation(parents[index], parentColour));
            below.Add(new LaneLink(lane, target, parentColour));
        }

        return below;
    }

    private int ClaimLane(List<int> claimable)
    {
        while (claimable.Count > 0)
        {
            var candidate = claimable[0];
            claimable.RemoveAt(0);

            if (candidate < _lanes.Count && _lanes[candidate] is null) return candidate;
        }

        _lanes.Add(null);

        return _lanes.Count - 1;
    }

    private void Reserve(int lane, Reservation reservation)
    {
        while (_lanes.Count <= lane) _lanes.Add(null);

        _lanes[lane] = reservation;
    }

    private void ReleaseIfPresent(int lane)
    {
        if (lane < _lanes.Count) _lanes[lane] = null;
    }

    private void TrimEmptyLanesOnTheRight()
    {
        while (_lanes.Count > 0 && _lanes[^1] is null)
            _lanes.RemoveAt(_lanes.Count - 1);
    }

    private static int CountLanes(
        int lane,
        List<LaneLink> above,
        List<LaneLink> below,
        List<LaneLink> through)
    {
        var highest = lane;

        foreach (var link in above) highest = Math.Max(highest, Math.Max(link.FromLane, link.ToLane));
        foreach (var link in below) highest = Math.Max(highest, Math.Max(link.FromLane, link.ToLane));
        foreach (var link in through) highest = Math.Max(highest, link.FromLane);

        return highest + 1;
    }
}
