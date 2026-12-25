using Avalonia;
using Avalonia.Media;

namespace Basalt.Shell.Controls;

/// <summary>
/// Draws the box-drawing and block characters as shapes instead of as glyphs. A glyph's height depends on the font
/// and on whichever font a missing character falls back to, so lines in neighbouring rows stop short of each other
/// and leave gaps; a shape fills its cell to the edge and always joins the next one.
/// </summary>
internal static class TerminalBoxDrawing
{
    /// <summary>The weight of one arm of a box-drawing character.</summary>
    private enum Arm
    {
        None,
        Light,
        Heavy,
        Double
    }

    private readonly record struct Arms(Arm Left, Arm Right, Arm Up, Arm Down);

    private const Arm N = Arm.None;
    private const Arm L = Arm.Light;
    private const Arm H = Arm.Heavy;
    private const Arm D = Arm.Double;

    private static readonly Dictionary<int, Arms> Characters = new()
    {
        [0x2500] = new(L, L, N, N), [0x2501] = new(H, H, N, N), [0x2502] = new(N, N, L, L), [0x2503] = new(N, N, H, H),
        [0x250C] = new(N, L, N, L), [0x250F] = new(N, H, N, H), [0x2510] = new(L, N, N, L), [0x2513] = new(H, N, N, H),
        [0x2514] = new(N, L, L, N), [0x2517] = new(N, H, H, N), [0x2518] = new(L, N, L, N), [0x251B] = new(H, N, H, N),
        [0x251C] = new(N, L, L, L), [0x2523] = new(N, H, H, H), [0x2524] = new(L, N, L, L), [0x252B] = new(H, N, H, H),
        [0x252C] = new(L, L, N, L), [0x2533] = new(H, H, N, H), [0x2534] = new(L, L, L, N), [0x253B] = new(H, H, H, N),
        [0x253C] = new(L, L, L, L), [0x254B] = new(H, H, H, H), [0x2550] = new(D, D, N, N), [0x2551] = new(N, N, D, D),
        [0x2574] = new(L, N, N, N), [0x2575] = new(N, N, L, N), [0x2576] = new(N, L, N, N),
        [0x2577] = new(N, N, N, L), [0x257C] = new(L, H, N, N), [0x257D] = new(N, N, L, H), [0x257E] = new(H, L, N, N),
        [0x257F] = new(N, N, H, L)
    };

    /// <summary>The rounded corners, which are drawn as arcs: down and right, down and left, up and left, up and right.</summary>
    private static readonly Dictionary<int, (bool Right, bool Down)> RoundedCorners = new()
    {
        [0x256D] = (true, true),
        [0x256E] = (false, true),
        [0x256F] = (false, false),
        [0x2570] = (true, false)
    };

    /// <summary>Shades, as the share of the cell that the foreground covers.</summary>
    private static readonly Dictionary<int, double> Shades = new()
    {
        [0x2591] = 0.25,
        [0x2592] = 0.5,
        [0x2593] = 0.75
    };

    public static bool Handles(int codePoint) =>
        Characters.ContainsKey(codePoint)
        || RoundedCorners.ContainsKey(codePoint)
        || Shades.ContainsKey(codePoint)
        || codePoint is >= 0x2580 and <= 0x2590 and not 0x2591;

    /// <summary>Draws a character into a cell. <paramref name="cell"/> must already lie on whole pixels.</summary>
    public static void Draw(DrawingContext context, int codePoint, Rect cell, Color color, double pixel)
    {
        var brush = new SolidColorBrush(color);

        if (Characters.TryGetValue(codePoint, out var arms))
        {
            DrawArms(context, brush, arms, cell, pixel);
            return;
        }

        if (RoundedCorners.TryGetValue(codePoint, out var corner))
        {
            DrawRoundedCorner(context, brush, corner.Right, corner.Down, cell, pixel);
            return;
        }

        if (Shades.TryGetValue(codePoint, out var share))
        {
            context.FillRectangle(new SolidColorBrush(color, share), cell);
            return;
        }

        DrawBlock(context, brush, codePoint, cell);
    }

    private static void DrawArms(DrawingContext context, IBrush brush, Arms arms, Rect cell, double pixel)
    {
        var light = Math.Max(pixel, Math.Round(cell.Height / 14 / pixel) * pixel);
        var heavy = light * 2;
        var centerX = Math.Round((cell.X + cell.Width / 2) / pixel) * pixel;
        var centerY = Math.Round((cell.Y + cell.Height / 2) / pixel) * pixel;

        DrawArm(context, brush, arms.Left, new Rect(cell.X, centerY, centerX - cell.X, 0), horizontal: true, light, heavy, pixel);
        DrawArm(context, brush, arms.Right, new Rect(centerX, centerY, cell.Right - centerX, 0), horizontal: true, light, heavy, pixel);
        DrawArm(context, brush, arms.Up, new Rect(centerX, cell.Y, 0, centerY - cell.Y), horizontal: false, light, heavy, pixel);
        DrawArm(context, brush, arms.Down, new Rect(centerX, centerY, 0, cell.Bottom - centerY), horizontal: false, light, heavy, pixel);
    }

    /// <summary>
    /// Draws one arm, a line from the centre of the cell to its edge along <paramref name="span"/>. Both ends are
    /// lengthened by half a line: at the centre that leaves no notch where two arms meet in a corner, and at the
    /// edge it runs into the next cell, whose line covers it.
    /// </summary>
    private static void DrawArm(
        DrawingContext context,
        IBrush brush,
        Arm arm,
        Rect span,
        bool horizontal,
        double light,
        double heavy,
        double pixel)
    {
        if (arm == Arm.None) return;

        var thickness = arm == Arm.Heavy ? heavy : light;
        var reach = thickness / 2;

        // A double line is two light ones, a light line's width apart.
        double[] offsets = arm == Arm.Double ? [-light, light] : [0];

        foreach (var offset in offsets)
        {
            // The line's own edges sit on whole pixels, or a one-pixel line is spread over two and looks grey.
            var across = Math.Round(((horizontal ? span.Y : span.X) + offset - thickness / 2) / pixel) * pixel;

            var line = horizontal
                ? new Rect(span.X - reach, across, span.Width + 2 * reach, thickness)
                : new Rect(across, span.Y - reach, thickness, span.Height + 2 * reach);

            context.FillRectangle(brush, line);
        }
    }

    private static void DrawRoundedCorner(DrawingContext context, IBrush brush, bool right, bool down, Rect cell, double pixel)
    {
        var thickness = Math.Max(pixel, Math.Round(cell.Height / 14 / pixel) * pixel);
        var centerX = Math.Round((cell.X + cell.Width / 2) / pixel) * pixel;
        var centerY = Math.Round((cell.Y + cell.Height / 2) / pixel) * pixel;
        var radius = Math.Min(cell.Width, cell.Height) / 2;
        var horizontalEnd = right ? cell.Right : cell.X;
        var verticalEnd = down ? cell.Bottom : cell.Y;
        var arcStartX = right ? centerX + radius : centerX - radius;
        var arcStartY = down ? centerY + radius : centerY - radius;

        var geometry = new StreamGeometry();

        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(centerX, verticalEnd), isFilled: false);
            path.LineTo(new Point(centerX, arcStartY));

            // Clockwise when the corner turns from vertical to horizontal in the same sense as ╭ and ╯.
            path.ArcTo(
                new Point(arcStartX, centerY),
                new Size(radius, radius),
                rotationAngle: 0,
                isLargeArc: false,
                right == down ? SweepDirection.CounterClockwise : SweepDirection.Clockwise);

            path.LineTo(new Point(horizontalEnd, centerY));
            path.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(brush, thickness), geometry);
    }

    /// <summary>Draws the block elements: the halves, the eighths and the full block.</summary>
    private static void DrawBlock(DrawingContext context, IBrush brush, int codePoint, Rect cell)
    {
        var rect = codePoint switch
        {
            0x2580 => new Rect(cell.X, cell.Y, cell.Width, cell.Height / 2),
            >= 0x2581 and <= 0x2587 => LowerBlock(cell, codePoint - 0x2580),
            0x2588 => cell,
            >= 0x2589 and <= 0x258F => LeftBlock(cell, 0x2590 - codePoint),
            _ => new Rect(cell.X + cell.Width / 2, cell.Y, cell.Width / 2, cell.Height)
        };

        context.FillRectangle(brush, rect);
    }

    private static Rect LowerBlock(Rect cell, int eighths)
    {
        var height = cell.Height * eighths / 8;

        return new Rect(cell.X, cell.Bottom - height, cell.Width, height);
    }

    private static Rect LeftBlock(Rect cell, int eighths) => new(cell.X, cell.Y, cell.Width * eighths / 8, cell.Height);
}
