using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Basalt.Shell.Controls;
using Basalt.Workspace.SourceControl;

namespace Basalt.Shell.Git;

/// <summary>
/// The commit list with its lane graph, drawn by hand and scrolled by hand.
/// </summary>
/// <remarks>
/// A list control builds a control tree per row, which is what made a
/// repository of tens of thousands of commits unusable in a normal ListBox.
/// This control owns no children: it keeps the rows as plain records and, each
/// time it renders, draws only the rows that intersect its viewport, so the
/// cost of a frame depends on the window's height and not on the length of the
/// history. The scroll bar sits next to it in <see cref="GitHistoryView"/> and
/// follows <see cref="VerticalOffset"/>.
/// </remarks>
internal sealed class HistoryGraphView : Control
{
    public const double RowHeight = 24;
    public const double LaneWidth = 16;
    public const double GraphMargin = 8;

    private const int MaxDrawnLanes = 20;
    private const double AuthorColumnWidth = 150;
    private const double DateColumnWidth = 80;
    private const double LineThickness = 2;
    private const double DotRadius = 4.5;
    private const double ChipHeight = 16;
    private const double ChipPadding = 5;
    private const double TextSize = PanelMetrics.FontSize;
    private const double ChipTextSize = PanelMetrics.SecondaryFontSize;

    private IReadOnlyList<HistoryEntry> _entries = [];
    private HistoryGraphPalette? _palette;
    private double _offset;
    private int _selectedIndex = -1;
    private int _hoverIndex = -1;
    private int _laneCount = 1;
    private int _lanesCountedUpTo;
    private (double Extent, double Viewport, double Offset) _lastNotified;

    public HistoryGraphView()
    {
        Focusable = true;
        ClipToBounds = true;

        // The selection is drawn in a different colour while the list has the focus.
        GotFocus += (_, _) => InvalidateVisual();
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            InvalidateVisual();
        };
        LostFocus += (_, _) => InvalidateVisual();
    }

    /// <summary>Raised when the scrollable height, the viewport or the offset changes.</summary>
    public event EventHandler? ViewportChanged;

    /// <summary>Raised when the selected row changes, with the commit or null for none.</summary>
    public event EventHandler<HistoryEntry?>? SelectionChanged;

    internal IReadOnlyList<HistoryEntry> Entries => _entries;

    /// <summary>How many rows the last render drew. For the tests, which prove only visible rows are drawn.</summary>
    internal int RenderedRowCount { get; private set; }

    public double ExtentHeight => _entries.Count * RowHeight;

    public double ViewportHeight => Bounds.Height;

    public double MaxOffset => Math.Max(0, ExtentHeight - Bounds.Height);

    public double VerticalOffset
    {
        get => _offset;
        set
        {
            var clamped = Math.Clamp(value, 0, MaxOffset);

            if (clamped == _offset) return;

            _offset = clamped;
            InvalidateVisual();
            NotifyViewport();
        }
    }

    public int SelectedIndex => _selectedIndex;

    public HistoryEntry? SelectedEntry =>
        _selectedIndex >= 0 && _selectedIndex < _entries.Count ? _entries[_selectedIndex] : null;

    /// <summary>The first row that is at least partly in the viewport.</summary>
    public int FirstVisibleRow => Math.Max(0, (int)Math.Floor(_offset / RowHeight));

    /// <summary>The width of the graph column, which grows with the lanes seen so far.</summary>
    public double GraphWidth => GraphMargin * 2 + Math.Min(_laneCount, MaxDrawnLanes) * LaneWidth;

    /// <summary>The x of a lane's centre, in this control's coordinates.</summary>
    public static double LaneCentreX(int lane) => GraphMargin + (lane + 0.5) * LaneWidth;

    /// <summary>The y of a row's top edge, in this control's coordinates.</summary>
    public double RowTop(int index) => index * RowHeight - _offset;

    /// <summary>The colours in use, so the tests can name the colour a lane must be drawn in.</summary>
    internal HistoryGraphPalette Palette => _palette ??= HistoryGraphPalette.For(this);

    /// <summary>Shows a new list of rows, keeping the scroll position where it still makes sense.</summary>
    public void SetEntries(IReadOnlyList<HistoryEntry> entries, string? keepSelectedSha = null)
    {
        _entries = entries;
        _laneCount = 1;
        _lanesCountedUpTo = 0;

        CountNewLanes();

        _selectedIndex = keepSelectedSha is null ? -1 : IndexOf(keepSelectedSha);
        _offset = Math.Clamp(_offset, 0, MaxOffset);

        InvalidateVisual();
        NotifyViewport();
    }

    /// <summary>Tells the control that rows were added to the list it was given.</summary>
    public void EntriesAppended()
    {
        CountNewLanes();
        InvalidateVisual();
        NotifyViewport();
    }

    /// <summary>
    /// Raises <see cref="ViewportChanged"/> only when something the scroll bar
    /// shows changed: it is also called from the layout pass, where an event
    /// that changes a sibling every time would keep layout from settling.
    /// </summary>
    private void NotifyViewport()
    {
        var now = (ExtentHeight, ViewportHeight, _offset);

        if (now == _lastNotified) return;

        _lastNotified = now;
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    public int IndexOf(string sha)
    {
        for (var index = 0; index < _entries.Count; index++)
        {
            if (string.Equals(_entries[index].Commit.Sha, sha, StringComparison.Ordinal)) return index;
        }

        return -1;
    }

    public void Select(int index, bool scrollIntoView = true)
    {
        var target = _entries.Count == 0 ? -1 : Math.Clamp(index, -1, _entries.Count - 1);

        if (target == _selectedIndex) return;

        _selectedIndex = target;

        if (scrollIntoView && target >= 0) ScrollIntoView(target);

        InvalidateVisual();
        SelectionChanged?.Invoke(this, SelectedEntry);
    }

    public void ScrollIntoView(int index)
    {
        var top = index * RowHeight;

        if (top < _offset) VerticalOffset = top;
        else if (top + RowHeight > _offset + Bounds.Height) VerticalOffset = top + RowHeight - Bounds.Height;
    }

    private void CountNewLanes()
    {
        for (; _lanesCountedUpTo < _entries.Count; _lanesCountedUpTo++)
            _laneCount = Math.Max(_laneCount, _entries[_lanesCountedUpTo].Graph.LaneCount);
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _palette = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != BoundsProperty) return;

        // A taller window can leave the offset past the new end of the list.
        _offset = Math.Clamp(_offset, 0, MaxOffset);
        NotifyViewport();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        Focus();

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var row = RowAt(e.GetPosition(this));

        if (row >= 0) Select(row);

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var row = RowAt(e.GetPosition(this));

        if (row == _hoverIndex) return;

        _hoverIndex = row;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_hoverIndex < 0) return;

        _hoverIndex = -1;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        VerticalOffset -= e.Delta.Y * RowHeight * 3;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        var page = Math.Max(1, (int)(Bounds.Height / RowHeight) - 1);

        int? target = e.Key switch
        {
            Key.Down => _selectedIndex + 1,
            Key.Up => _selectedIndex < 0 ? 0 : _selectedIndex - 1,
            Key.PageDown => _selectedIndex + page,
            Key.PageUp => _selectedIndex - page,
            Key.Home => 0,
            Key.End => _entries.Count - 1,
            _ => null
        };

        if (target is not { } row) return;

        // Up on the first row and Page Up near it stay on the first row:
        // Select takes -1 to mean "no selection", which would clear the details.
        if (_entries.Count > 0) Select(Math.Clamp(row, 0, _entries.Count - 1));

        e.Handled = true;
    }

    private int RowAt(Point position)
    {
        var row = (int)Math.Floor((position.Y + _offset) / RowHeight);

        return position.Y >= 0 && row >= 0 && row < _entries.Count ? row : -1;
    }

    public override void Render(DrawingContext context)
    {
        var palette = Palette;

        context.FillRectangle(new SolidColorBrush(palette.Background), new Rect(Bounds.Size));

        RenderedRowCount = 0;

        if (_entries.Count == 0 || Bounds.Height <= 0) return;

        var first = FirstVisibleRow;
        var last = Math.Min(_entries.Count - 1, (int)Math.Floor((_offset + Bounds.Height) / RowHeight));

        var pens = palette.Lanes
            .Select(colour => new Pen(new SolidColorBrush(colour), LineThickness, lineCap: PenLineCap.Round))
            .ToArray();

        var now = DateTimeOffset.Now;

        for (var index = first; index <= last; index++)
        {
            DrawRow(context, palette, pens, index, RowTop(index), now);
            RenderedRowCount++;
        }
    }

    private void DrawRow(
        DrawingContext context,
        HistoryGraphPalette palette,
        Pen[] pens,
        int index,
        double top,
        DateTimeOffset now)
    {
        var entry = _entries[index];
        var selected = index == _selectedIndex;
        var focused = IsFocused;

        var textColour = palette.Text;

        if (selected)
        {
            textColour = focused ? palette.ActiveSelectionText : palette.Text;

            context.FillRectangle(
                new SolidColorBrush(focused ? palette.ActiveSelection : palette.InactiveSelection),
                new Rect(0, top, Bounds.Width, RowHeight));
        }
        else if (index == _hoverIndex)
        {
            context.FillRectangle(
                new SolidColorBrush(palette.Hover), new Rect(0, top, Bounds.Width, RowHeight));
        }

        DrawGraph(context, palette, pens, entry.Graph, top);

        var secondary = selected && focused ? palette.ActiveSelectionText : palette.SecondaryText;

        var dateLeft = Bounds.Width - DateColumnWidth;
        var authorLeft = dateLeft - AuthorColumnWidth;

        DrawText(
            context,
            RelativeDate.Format(entry.Commit.When, now),
            ChipTextSize,
            FontWeight.Normal,
            secondary,
            new Point(dateLeft, top),
            DateColumnWidth - 8);

        DrawText(
            context,
            entry.Commit.Author,
            ChipTextSize,
            FontWeight.Normal,
            secondary,
            new Point(authorLeft, top),
            AuthorColumnWidth - 8);

        var textLeft = GraphWidth + 4;
        var textRight = authorLeft - 8;

        if (textRight <= textLeft) return;

        var subjectLeft = DrawChips(context, palette, entry, top, textLeft, textRight, selected && focused);

        DrawText(
            context,
            entry.Commit.Subject,
            TextSize,
            FontWeight.Normal,
            textColour,
            new Point(subjectLeft, top),
            textRight - subjectLeft);
    }

    private void DrawGraph(
        DrawingContext context,
        HistoryGraphPalette palette,
        Pen[] pens,
        HistoryGraphRow graph,
        double top)
    {
        var centreY = top + RowHeight / 2;
        var bottom = top + RowHeight;

        using var clip = context.PushClip(new Rect(0, top, GraphWidth, RowHeight));

        foreach (var link in graph.Through)
        {
            var x = LaneCentreX(link.FromLane);

            context.DrawLine(PenFor(pens, link.Colour), new Point(x, top), new Point(x, bottom));
        }

        foreach (var link in graph.Above)
        {
            DrawConnector(
                context,
                PenFor(pens, link.Colour),
                new Point(LaneCentreX(link.FromLane), top),
                new Point(LaneCentreX(graph.Lane), centreY));
        }

        foreach (var link in graph.Below)
        {
            DrawConnector(
                context,
                PenFor(pens, link.Colour),
                new Point(LaneCentreX(graph.Lane), centreY),
                new Point(LaneCentreX(link.ToLane), bottom));
        }

        var dotColour = palette.LaneColour(graph.Colour);
        var dot = new Point(LaneCentreX(graph.Lane), centreY);

        // A merge is a hollow dot, so that the commits that join branches stand
        // out from the ones that continue them.
        if (graph.Below.Count > 1)
        {
            context.DrawEllipse(
                new SolidColorBrush(palette.Background),
                new Pen(new SolidColorBrush(dotColour), LineThickness),
                dot,
                DotRadius - 1,
                DotRadius - 1);

            return;
        }

        context.DrawEllipse(new SolidColorBrush(dotColour), null, dot, DotRadius, DotRadius);
    }

    private static Pen PenFor(Pen[] pens, int colour) => pens[colour % pens.Length];

    /// <summary>
    /// A straight line between two points in the same lane, otherwise an S-curve
    /// that leaves and arrives vertically so it joins the straight lines on
    /// either side without a corner.
    /// </summary>
    private static void DrawConnector(DrawingContext context, Pen pen, Point from, Point to)
    {
        if (from.X == to.X)
        {
            context.DrawLine(pen, from, to);
            return;
        }

        var geometry = new StreamGeometry();

        using (var figure = geometry.Open())
        {
            var halfway = (to.Y - from.Y) / 2;

            figure.BeginFigure(from, isFilled: false);
            figure.CubicBezierTo(
                new Point(from.X, from.Y + halfway),
                new Point(to.X, to.Y - halfway),
                to);
            figure.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
    }

    /// <summary>Draws the branch and tag labels of a commit and returns where the subject starts.</summary>
    private double DrawChips(
        DrawingContext context,
        HistoryGraphPalette palette,
        HistoryEntry entry,
        double top,
        double left,
        double right,
        bool onActiveSelection)
    {
        var x = left;
        var laneColour = palette.LaneColour(entry.Graph.Colour);

        foreach (var reference in entry.Commit.Refs)
        {
            var weight = reference.IsHead ? FontWeight.SemiBold : FontWeight.Normal;
            var label = Format(reference.Name, ChipTextSize, weight, Brushes.Black);
            var width = label.Width + ChipPadding * 2;

            if (x + width > right) break;

            var rect = new Rect(x, top + (RowHeight - ChipHeight) / 2, width, ChipHeight);
            var textColour = palette.Text;

            if (reference.IsHead)
            {
                context.DrawRectangle(new SolidColorBrush(palette.Accent), null, rect, 3, 3);
                textColour = palette.ActiveSelectionText;
            }
            else if (reference.Kind == HistoryRefKind.RemoteBranch)
            {
                context.DrawRectangle(
                    null, new Pen(new SolidColorBrush(laneColour), 1), rect, 3, 3);
                textColour = onActiveSelection ? palette.ActiveSelectionText : palette.SecondaryText;
            }
            else
            {
                // Tags use the theme's warning colour wherever they sit, so a tag
                // reads as a tag on every lane.
                var fill = reference.Kind == HistoryRefKind.Tag ? palette.Lanes[2] : laneColour;

                context.DrawRectangle(
                    new SolidColorBrush(fill, 0.28),
                    new Pen(new SolidColorBrush(fill), 1),
                    rect,
                    3,
                    3);

                textColour = onActiveSelection ? palette.ActiveSelectionText : palette.Text;
            }

            DrawText(
                context,
                reference.Name,
                ChipTextSize,
                weight,
                textColour,
                new Point(x + ChipPadding, top),
                width);

            x += width + 4;
        }

        return x;
    }

    private static FormattedText Format(string text, double size, FontWeight weight, IBrush brush) => new(
        text,
        CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight,
        new Typeface(FontFamily.Default, FontStyle.Normal, weight),
        size,
        brush);

    /// <summary>Draws text vertically centred in a row, trimmed with an ellipsis to the width given.</summary>
    private static void DrawText(
        DrawingContext context,
        string text,
        double size,
        FontWeight weight,
        Color colour,
        Point rowOrigin,
        double maxWidth)
    {
        if (maxWidth <= 0) return;

        var formatted = Format(text, size, weight, new SolidColorBrush(colour));

        formatted.MaxTextWidth = maxWidth;
        formatted.MaxTextHeight = RowHeight;
        formatted.Trimming = TextTrimming.CharacterEllipsis;

        context.DrawText(
            formatted, new Point(rowOrigin.X, rowOrigin.Y + (RowHeight - formatted.Height) / 2));
    }
}
