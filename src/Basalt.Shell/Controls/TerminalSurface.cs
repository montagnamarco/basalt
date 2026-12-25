using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>
/// Draws a terminal's cells. It owns the font, works out how many columns and rows fit, and paints a
/// <see cref="TerminalSnapshot"/>: runs of cells that share a style go out as one piece of text, backgrounds and
/// the selection as rectangles, the cursor on top.
/// </summary>
/// <remarks>
/// The cell width is the font's own advance, not a rounded one: text in a run is laid out with that advance, so a
/// rounded cell would let a long run drift away from the columns it should sit on. Rows are a whole number of
/// device pixels tall, so their backgrounds meet without a seam.
/// </remarks>
internal sealed class TerminalSurface : Control
{
    /// <summary>Space kept free around the cells, in device-independent pixels.</summary>
    internal static readonly Thickness ContentPadding = new(8, 4);

    private readonly Dictionary<Color, SolidColorBrush> _brushes = [];
    private readonly StringBuilder _run = new();

    private readonly FontFamily _fontFamily = new("Menlo,Consolas,DejaVu Sans Mono,monospace");
    private double _fontSize = 12;
    private Size _cellSize;
    private double _scaling = 1;
    private TerminalSnapshot? _snapshot;
    private TerminalPosition? _selectionStart;
    private TerminalPosition? _selectionEnd;
    private bool _focused;
    private int _columns = 80;
    private int _rows = 24;

    public TerminalSurface()
    {
        ClipToBounds = true;
        Palette = new TerminalPalette(Colors.Black, Colors.White, Colors.DarkBlue, Colors.White);
        MeasureCell();
    }

    public TerminalPalette Palette { get; set; }

    /// <summary>The size of one cell in device-independent pixels.</summary>
    public Size CellSize => _cellSize;

    /// <summary>Columns that fit in the control.</summary>
    public int Columns => _columns;

    /// <summary>Rows that fit in the control.</summary>
    public int Rows => _rows;

    /// <summary>Raised during layout when the number of columns or rows that fit has changed.</summary>
    public event EventHandler? GridSizeChanged;

    public void SetFontSize(double size)
    {
        _fontSize = size;
        MeasureCell();
        UpdateGrid(Bounds.Size);
        InvalidateVisual();
    }

    /// <summary>Shows a snapshot, with the selection and whether the terminal has the keyboard.</summary>
    public void Present(TerminalSnapshot snapshot, TerminalPosition? selectionStart, TerminalPosition? selectionEnd, bool focused)
    {
        _snapshot = snapshot;
        _selectionStart = selectionStart;
        _selectionEnd = selectionEnd;
        _focused = focused;
        InvalidateVisual();
    }

    /// <summary>
    /// The row and column under a point, clamped to the grid. A point above or below the grid is reported through
    /// <paramref name="overflow"/> as -1 or 1, so a drag that leaves the control can scroll.
    /// </summary>
    public (int Row, int Column) CellAt(Point point, out int overflow)
    {
        var row = (int)Math.Floor((point.Y - ContentPadding.Top) / _cellSize.Height);
        var column = (int)Math.Floor((point.X - ContentPadding.Left) / _cellSize.Width);
        var rows = _snapshot?.Rows ?? _rows;
        var columns = _snapshot?.Columns ?? _columns;

        overflow = row < 0 ? -1 : row >= rows ? 1 : 0;

        return (Math.Clamp(row, 0, rows - 1), Math.Clamp(column, 0, columns - 1));
    }

    private void MeasureCell()
    {
        var typeface = new Typeface(_fontFamily);
        var sample = new FormattedText(
            new string('M', 64),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            _fontSize,
            Brushes.Black);

        _scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

        // Whole device pixels for the height, so that the rows' backgrounds meet exactly.
        var height = Math.Ceiling(sample.Height * _scaling) / _scaling;
        _cellSize = new Size(sample.WidthIncludingTrailingWhitespace / 64, height);
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    protected override Size ArrangeOverride(Size finalSize)
    {
        UpdateGrid(finalSize);

        return finalSize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The scale is only known once the control is in a window.
        MeasureCell();
        UpdateGrid(Bounds.Size);
    }

    private void UpdateGrid(Size size)
    {
        var columns = (int)Math.Floor((size.Width - ContentPadding.Left - ContentPadding.Right) / _cellSize.Width);
        var rows = (int)Math.Floor((size.Height - ContentPadding.Top - ContentPadding.Bottom) / _cellSize.Height);

        columns = Math.Max(columns, 0);
        rows = Math.Max(rows, 0);

        if (columns == _columns && rows == _rows) return;

        _columns = columns;
        _rows = rows;
        GridSizeChanged?.Invoke(this, EventArgs.Empty);
    }

    private SolidColorBrush BrushOf(Color color)
    {
        if (_brushes.TryGetValue(color, out var brush)) return brush;

        brush = new SolidColorBrush(color);
        _brushes[color] = brush;

        return brush;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(BrushOf(Palette.Background), new Rect(Bounds.Size));

        if (_snapshot is not { } snapshot) return;

        _scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? _scaling;

        for (var row = 0; row < snapshot.Rows; row++)
        {
            var top = ContentPadding.Top + row * _cellSize.Height;

            DrawBackgrounds(context, snapshot, row, top);
            DrawTexts(context, snapshot, row, top);
        }

        DrawCursor(context, snapshot);
    }

    /// <summary>The device pixel size, which the lines and edges that must not blur are rounded to.</summary>
    private double Pixel => 1 / _scaling;

    private double ColumnLeft(int column) =>
        Math.Round((ContentPadding.Left + column * _cellSize.Width) * _scaling) / _scaling;

    /// <summary>What a cell looks like once inverse, faint, hidden and the selection are applied.</summary>
    private readonly record struct CellLook(Color Foreground, Color Background, bool Selected);

    private CellLook LookOf(TerminalSnapshot snapshot, int row, int column)
    {
        var cell = snapshot[row, column];
        var style = cell.Style;
        var foreground = Palette.Resolve(style.Foreground, foreground: true);
        var background = Palette.Resolve(style.Background, foreground: false);

        if (style.Has(TerminalAttributes.Inverse)) (foreground, background) = (background, foreground);
        if (style.Has(TerminalAttributes.Dim)) foreground = Palette.Faint(foreground);
        if (style.Has(TerminalAttributes.Hidden)) foreground = background;

        var selected = IsSelected(snapshot.TopLine + row, column);

        return selected
            ? new CellLook(Palette.SelectionForeground, Palette.SelectionBackground, true)
            : new CellLook(foreground, background, false);
    }

    private bool IsSelected(long line, int column)
    {
        if (_selectionStart is not { } start || _selectionEnd is not { } end) return false;

        var first = start < end ? start : end;
        var last = start < end ? end : start;
        var position = new TerminalPosition(line, column);

        return position >= first && position <= last;
    }

    private void DrawBackgrounds(DrawingContext context, TerminalSnapshot snapshot, int row, double top)
    {
        var bottom = Math.Round((top + _cellSize.Height) * _scaling) / _scaling;
        var runStart = 0;
        var runColor = LookOf(snapshot, row, 0).Background;

        for (var column = 1; column <= snapshot.Columns; column++)
        {
            var color = column < snapshot.Columns ? LookOf(snapshot, row, column).Background : default;
            if (column < snapshot.Columns && color == runColor) continue;

            if (runColor != Palette.Background)
            {
                var left = ColumnLeft(runStart);
                var rect = new Rect(left, top, ColumnLeft(column) - left, bottom - top);
                context.FillRectangle(BrushOf(runColor), rect);
            }

            runStart = column;
            runColor = color;
        }
    }

    /// <summary>The identity of a run of text: cells with the same look and the same font choice draw together.</summary>
    private readonly record struct RunStyle(Color Color, bool Bold, bool Italic, bool Underline, bool Strikethrough);

    private RunStyle RunStyleOf(in TerminalCell cell, CellLook look) => new(
        look.Foreground,
        cell.Style.Has(TerminalAttributes.Bold),
        cell.Style.Has(TerminalAttributes.Italic),
        cell.Style.Has(TerminalAttributes.Underline),
        cell.Style.Has(TerminalAttributes.Strikethrough));

    private void DrawTexts(DrawingContext context, TerminalSnapshot snapshot, int row, double top)
    {
        var runStart = -1;
        var runStyle = default(RunStyle);
        var runColumns = 0;

        for (var column = 0; column < snapshot.Columns; column++)
        {
            ref readonly var cell = ref snapshot[row, column];
            if (cell.Span == TerminalCellSpan.WideTail) continue;

            var look = LookOf(snapshot, row, column);
            var style = RunStyleOf(cell, look);
            var plain = cell.Span == TerminalCellSpan.Single
                && cell.Cluster is null
                && cell.CodePoint < 0x10000
                && !TerminalBoxDrawing.Handles(cell.CodePoint);

            if (runStart >= 0 && (!plain || style != runStyle))
            {
                FlushRun(context, row, top, runStart, runColumns, runStyle);
                runStart = -1;
            }

            if (!plain)
            {
                DrawSpecialCell(context, snapshot, row, column, top, look, style);
                continue;
            }

            if (runStart < 0)
            {
                runStart = column;
                runStyle = style;
                runColumns = 0;
                _run.Clear();
            }

            _run.Append(cell.CodePoint == 0 ? ' ' : (char)cell.CodePoint);
            runColumns++;
        }

        if (runStart >= 0) FlushRun(context, row, top, runStart, runColumns, runStyle);
    }

    /// <summary>
    /// Draws a wide character, a cluster or a box-drawing character on its own, at its own column, so that a glyph
    /// from a fallback font cannot push the cells after it out of place.
    /// </summary>
    private void DrawSpecialCell(
        DrawingContext context,
        TerminalSnapshot snapshot,
        int row,
        int column,
        double top,
        CellLook look,
        RunStyle style)
    {
        ref readonly var cell = ref snapshot[row, column];
        var left = ColumnLeft(column);
        var width = ColumnLeft(column + cell.Width) - left;
        var bottom = Math.Round((top + _cellSize.Height) * _scaling) / _scaling;

        if (TerminalBoxDrawing.Handles(cell.CodePoint))
        {
            TerminalBoxDrawing.Draw(context, cell.CodePoint, new Rect(left, top, width, bottom - top), look.Foreground, Pixel);
            return;
        }

        if (cell.IsEmpty || cell.CodePoint == ' ') return;

        DrawText(context, cell.Text, new Point(left, top), style);
        DrawLines(context, left, top, width, style);
    }

    private void FlushRun(DrawingContext context, int row, double top, int startColumn, int columns, RunStyle style)
    {
        var text = _run.ToString();
        var left = ColumnLeft(startColumn);
        var width = ColumnLeft(startColumn + columns) - left;

        if (text.AsSpan().Trim(' ').Length > 0) DrawText(context, text, new Point(left, top), style);

        DrawLines(context, left, top, width, style);
        _run.Clear();
    }

    private void DrawText(DrawingContext context, string text, Point origin, RunStyle style)
    {
        var typeface = new Typeface(
            _fontFamily,
            style.Italic ? FontStyle.Italic : FontStyle.Normal,
            style.Bold ? FontWeight.Bold : FontWeight.Normal);

        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            _fontSize,
            BrushOf(style.Color));

        context.DrawText(formatted, new Point(origin.X, origin.Y + (_cellSize.Height - formatted.Height) / 2));
    }

    private void DrawLines(DrawingContext context, double left, double top, double width, RunStyle style)
    {
        if (!style.Underline && !style.Strikethrough) return;

        var brush = BrushOf(style.Color);
        var thickness = Math.Max(Pixel, Math.Round(_fontSize / 14 * _scaling) / _scaling);

        if (style.Underline)
        {
            var y = Math.Round((top + _cellSize.Height - thickness - Pixel) * _scaling) / _scaling;
            context.FillRectangle(brush, new Rect(left, y, width, thickness));
        }

        if (style.Strikethrough)
        {
            var y = Math.Round((top + _cellSize.Height / 2) * _scaling) / _scaling;
            context.FillRectangle(brush, new Rect(left, y, width, thickness));
        }
    }

    private void DrawCursor(DrawingContext context, TerminalSnapshot snapshot)
    {
        if (!snapshot.Modes.CursorVisible || snapshot.CursorRow < 0 || !snapshot.IsLive) return;

        var column = Math.Min(snapshot.CursorColumn, snapshot.Columns - 1);
        var top = ContentPadding.Top + snapshot.CursorRow * _cellSize.Height;
        var bottom = Math.Round((top + _cellSize.Height) * _scaling) / _scaling;
        var left = ColumnLeft(column);
        var width = ColumnLeft(column + Math.Max(1, snapshot[snapshot.CursorRow, column].Width)) - left;
        var color = Palette.Foreground;

        switch (snapshot.Modes.CursorShape)
        {
            case TerminalCursorShape.Bar:
                var barWidth = Math.Max(Pixel, Math.Round(2 * _scaling) / _scaling);
                context.FillRectangle(BrushOf(CursorColor(color)), new Rect(left, top, barWidth, bottom - top));
                break;

            case TerminalCursorShape.Underline:
                var lineHeight = Math.Max(Pixel, Math.Round(2 * _scaling) / _scaling);
                context.FillRectangle(BrushOf(CursorColor(color)), new Rect(left, bottom - lineHeight, width, lineHeight));
                break;

            default:
                DrawBlockCursor(context, snapshot, column, new Rect(left, top, width, bottom - top));
                break;
        }
    }

    /// <summary>The cursor's colour: the text colour while the terminal has the keyboard, faint while it does not.</summary>
    private Color CursorColor(Color color) => _focused ? color : Palette.Faint(color);

    private void DrawBlockCursor(DrawingContext context, TerminalSnapshot snapshot, int column, Rect cellRect)
    {
        var color = Palette.Foreground;

        if (!_focused)
        {
            // An outline, so the character under it stays readable and a terminal without the keyboard looks idle.
            context.DrawRectangle(null, new Pen(BrushOf(Palette.Faint(color)), Pixel), cellRect.Deflate(Pixel / 2));
            return;
        }

        context.FillRectangle(BrushOf(color), cellRect);

        ref readonly var cell = ref snapshot[snapshot.CursorRow, column];
        if (cell.IsEmpty || cell.CodePoint == ' ') return;

        var style = new RunStyle(Palette.Background, cell.Style.Has(TerminalAttributes.Bold), cell.Style.Has(TerminalAttributes.Italic), false, false);
        DrawText(context, cell.Text, cellRect.TopLeft, style);
    }
}
