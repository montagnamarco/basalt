using System.Drawing;
using System.Windows.Forms.VisualStyles;

namespace System.Windows.Forms;

/// <summary>Draws a track bar's track, ticks and thumb in the classic Windows 2000 look.</summary>
public static class TrackBarRenderer
{
    /// <summary>The thumb Basalt's classic TrackBar draws: a flat 11x21 shape pointing along the track.</summary>
    private static readonly Size HorizontalThumbSize = new(11, 21);

    private static readonly Size VerticalThumbSize = new(21, 11);

    /// <summary>Always false: Basalt never loads a visual style, so TrackBarRenderer always draws the classic look.</summary>
    public static bool IsSupported => false;

    public static void DrawHorizontalTrack(Graphics g, Rectangle bounds)
    {
        ArgumentNullException.ThrowIfNull(g);

        var groove = new Rectangle(bounds.Left, bounds.Top + bounds.Height / 2 - 2, bounds.Width, 4);
        ControlPaint.DrawBorder3D(g, groove, Border3DStyle.Sunken);
    }

    public static void DrawVerticalTrack(Graphics g, Rectangle bounds)
    {
        ArgumentNullException.ThrowIfNull(g);

        var groove = new Rectangle(bounds.Left + bounds.Width / 2 - 2, bounds.Top, 4, bounds.Height);
        ControlPaint.DrawBorder3D(g, groove, Border3DStyle.Sunken);
    }

    public static void DrawHorizontalTicks(Graphics g, Rectangle bounds, int numTicks, EdgeStyle edgeStyle) =>
        DrawTicks(g, bounds, numTicks, horizontal: true);

    public static void DrawVerticalTicks(Graphics g, Rectangle bounds, int numTicks, EdgeStyle edgeStyle) =>
        DrawTicks(g, bounds, numTicks, horizontal: false);

    public static void DrawHorizontalThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPlainThumb(g, bounds, state);

    public static void DrawVerticalThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPlainThumb(g, bounds, state);

    public static void DrawTopPointingThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPointedThumb(g, bounds, state, PointingTo.Top);

    public static void DrawBottomPointingThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPointedThumb(g, bounds, state, PointingTo.Bottom);

    public static void DrawLeftPointingThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPointedThumb(g, bounds, state, PointingTo.Left);

    public static void DrawRightPointingThumb(Graphics g, Rectangle bounds, TrackBarThumbState state) => DrawPointedThumb(g, bounds, state, PointingTo.Right);

    public static Size GetTopPointingThumbSize(Graphics g, TrackBarThumbState state) => HorizontalThumbSize;

    public static Size GetBottomPointingThumbSize(Graphics g, TrackBarThumbState state) => HorizontalThumbSize;

    public static Size GetLeftPointingThumbSize(Graphics g, TrackBarThumbState state) => VerticalThumbSize;

    public static Size GetRightPointingThumbSize(Graphics g, TrackBarThumbState state) => VerticalThumbSize;

    private enum PointingTo { Top, Bottom, Left, Right }

    private static void DrawTicks(Graphics g, Rectangle bounds, int numTicks, bool horizontal)
    {
        ArgumentNullException.ThrowIfNull(g);
        if (numTicks <= 0) return;

        using var pen = new Pen(SystemColors.ControlDark);

        for (var i = 0; i < numTicks; i++)
        {
            var fraction = numTicks == 1 ? 0f : i / (float)(numTicks - 1);

            if (horizontal)
            {
                var x = bounds.Left + fraction * (bounds.Width - 1);
                g.DrawLine(pen, x, bounds.Top, x, bounds.Bottom);
            }
            else
            {
                var y = bounds.Top + fraction * (bounds.Height - 1);
                g.DrawLine(pen, bounds.Left, y, bounds.Right, y);
            }
        }
    }

    private static void DrawPlainThumb(Graphics g, Rectangle bounds, TrackBarThumbState state)
    {
        ArgumentNullException.ThrowIfNull(g);

        ControlPaint.DrawButton(g, bounds, ToButtonState(state));
    }

    private static void DrawPointedThumb(Graphics graphics, Rectangle bounds, TrackBarThumbState state, PointingTo pointingTo)
    {
        ArgumentNullException.ThrowIfNull(graphics);

        var horizontal = pointingTo is PointingTo.Top or PointingTo.Bottom;
        var width = horizontal ? bounds.Width : bounds.Height;
        var height = horizontal ? bounds.Height : bounds.Width;
        var pointsTowardStart = pointingTo is PointingTo.Top or PointingTo.Left;
        if (width != 11 || height != 22)
        {
            ControlPaint.DrawButton(graphics, bounds, ToButtonState(state));
            return;
        }

        for (var row = 0; row < height; row++)
        {
            var distanceFromPoint = pointsTowardStart ? row : height - 1 - row;
            var inset = Math.Max(0, 5 - distanceFromPoint);
            for (var column = inset; column < width - inset; column++)
            {
                var color = PointedThumbPixel(column, row, inset, height, pointsTowardStart);
                var x = horizontal ? bounds.Left + column : bounds.Left + row;
                var y = horizontal ? bounds.Top + row : bounds.Top + column;
                // The native disabled thumb leaves the first tapered row unstippled.
                if (state == TrackBarThumbState.Disabled && color == SystemColors.Control
                    && distanceFromPoint != 4 && row > 1 && row < height - 2 && (x + y) % 2 != 0)
                {
                    color = SystemColors.ControlLightLight;
                }
                using var pixel = new SolidBrush(color);
                graphics.FillRectangle(pixel, x, y, 1, 1);
            }
        }
    }

    private static Color PointedThumbPixel(int column, int row, int inset, int height, bool pointsTowardStart)
    {
        if (pointsTowardStart && row == height - 1) return SystemColors.ControlDarkDark;
        if (!pointsTowardStart && row == 0)
            return column == 10 ? SystemColors.ControlDarkDark : SystemColors.ControlLightLight;
        if (column == 10 - inset) return SystemColors.ControlDarkDark;
        if (column == inset) return SystemColors.ControlLightLight;
        if (column == 9 - inset || pointsTowardStart && row == height - 2) return SystemColors.ControlDark;
        if (column == inset + 1 || !pointsTowardStart && row == 1) return SystemColors.ControlLight;
        return SystemColors.Control;
    }

    private static ButtonState ToButtonState(TrackBarThumbState state) => state switch
    {
        TrackBarThumbState.Pressed => ButtonState.Pushed,
        TrackBarThumbState.Disabled => ButtonState.Inactive,
        _ => ButtonState.Normal,
    };
}
