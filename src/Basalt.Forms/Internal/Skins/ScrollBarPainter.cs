using System.Drawing;
using System.Windows.Forms.Internal.Rendering;

namespace System.Windows.Forms.Internal.Skins;

/// <summary>
/// Draws a classic Windows scroll bar: two arrow buttons, a dithered
/// track and a raised thumb. Shared by <see cref="ScrollBar"/> and meant for
/// a window's own scroll bars too, which have no control of their own to
/// paint from.
/// </summary>
internal static partial class ScrollBarPainter
{
    /// <summary>Which part, if any, is pressed and so drawn sunken.</summary>
    internal enum PressedPart
    {
        None,
        LineUpButton,
        LineDownButton,
        Thumb,
    }

    /// <summary>The square size of each arrow button: the same width Windows gives a scroll bar.</summary>
    internal const int ButtonSize = NonClientArea.ScrollBarSize;

    /// <summary>The smallest a thumb ever shrinks to, so it never disappears under a tiny LargeChange.</summary>
    internal const int MinimumThumbLength = 8;

    /// <summary>The up/left arrow button, at the start of the bar.</summary>
    internal static Rectangle LineUpButtonBounds(Orientation orientation, Rectangle bounds)
    {
        return orientation == Orientation.Horizontal
            ? new Rectangle(bounds.Left, bounds.Top, Math.Min(ButtonSize, bounds.Width), bounds.Height)
            : new Rectangle(bounds.Left, bounds.Top, bounds.Width, Math.Min(ButtonSize, bounds.Height));
    }

    /// <summary>The down/right arrow button, at the end of the bar.</summary>
    internal static Rectangle LineDownButtonBounds(Orientation orientation, Rectangle bounds)
    {
        var size = orientation == Orientation.Horizontal ? Math.Min(ButtonSize, bounds.Width) : Math.Min(ButtonSize, bounds.Height);

        return orientation == Orientation.Horizontal
            ? new Rectangle(bounds.Right - size, bounds.Top, size, bounds.Height)
            : new Rectangle(bounds.Left, bounds.Bottom - size, bounds.Width, size);
    }

    /// <summary>The track between the two buttons, where the thumb travels.</summary>
    internal static Rectangle TrackBounds(Orientation orientation, Rectangle bounds)
    {
        var up = LineUpButtonBounds(orientation, bounds);
        var down = LineDownButtonBounds(orientation, bounds);

        return orientation == Orientation.Horizontal
            ? Rectangle.FromLTRB(up.Right, bounds.Top, down.Left, bounds.Bottom)
            : Rectangle.FromLTRB(bounds.Left, up.Bottom, bounds.Right, down.Top);
    }

    /// <summary>Draws the whole bar: the dithered track, the two buttons, and the thumb on top of it.</summary>
    internal static void Draw(Graphics graphics, Orientation orientation, Rectangle bounds, Rectangle thumbBounds, PressedPart pressed, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(graphics);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        DrawTrack(graphics, TrackBounds(orientation, bounds));

        var up = LineUpButtonBounds(orientation, bounds);
        var down = LineDownButtonBounds(orientation, bounds);
        var upArrow = orientation == Orientation.Horizontal ? ScrollButton.Left : ScrollButton.Up;
        var downArrow = orientation == Orientation.Horizontal ? ScrollButton.Right : ScrollButton.Down;

        DrawArrowButton(graphics, up, upArrow, pressed == PressedPart.LineUpButton, enabled);
        DrawArrowButton(graphics, down, downArrow, pressed == PressedPart.LineDownButton, enabled);

        if (!thumbBounds.IsEmpty) DrawThumb(graphics, thumbBounds, pressed == PressedPart.Thumb);
    }

    private static void DrawArrowButton(Graphics graphics, Rectangle bounds, ScrollButton direction, bool pushed, bool enabled)
    {
        DrawClassicButton(graphics, bounds, pushed);
        var centerX = bounds.Left + bounds.Width / 2;
        var centerY = bounds.Top + bounds.Height / 2;
        if (pushed)
        {
            centerX++;
            centerY++;
        }

        if (!enabled)
        {
            DrawArrowGlyph(graphics, centerX + 1, centerY + 1, direction, SystemColors.ControlLightLight);
        }

        DrawArrowGlyph(graphics, centerX, centerY, direction, enabled ? SystemColors.ControlText : SystemColors.ControlDark);
    }

    private static void DrawArrowGlyph(Graphics graphics, int centerX, int centerY, ScrollButton direction, Color color)
    {
        using var brush = new SolidBrush(ClassicControlPalette.Resolve(color));

        for (var step = 0; step < 4; step++)
        {
            switch (direction)
            {
                case ScrollButton.Left:
                    graphics.FillRectangle(brush, centerX - 3 + step, centerY - step, 1, 2 * step + 1);
                    break;
                case ScrollButton.Right:
                    graphics.FillRectangle(brush, centerX + 2 - step, centerY - step, 1, 2 * step + 1);
                    break;
                case ScrollButton.Up:
                    graphics.FillRectangle(brush, centerX - step, centerY - 2 + step, 2 * step + 1, 1);
                    break;
                case ScrollButton.Down:
                    graphics.FillRectangle(brush, centerX - step, centerY + 2 - step, 2 * step + 1, 1);
                    break;
            }
        }
    }

    private static void DrawClassicButton(Graphics graphics, Rectangle bounds, bool pushed)
    {
        if (pushed || bounds.Width < 4 || bounds.Height < 4)
        {
            ControlPaint.DrawButton(graphics, bounds, pushed ? ButtonState.Pushed : ButtonState.Normal);
            return;
        }

        using var face = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.Control));
        using var outerLight = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.ControlLight));
        using var outerDark = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.ControlDarkDark));
        using var innerLight = new SolidBrush(SystemColors.ControlLightLight);
        using var innerDark = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.ControlDark));

        graphics.FillRectangle(face, bounds);
        graphics.FillRectangle(outerLight, bounds.Left, bounds.Top, bounds.Width - 1, 1);
        graphics.FillRectangle(outerLight, bounds.Left, bounds.Top, 1, bounds.Height - 1);
        graphics.FillRectangle(outerDark, bounds.Left, bounds.Bottom - 1, bounds.Width, 1);
        graphics.FillRectangle(outerDark, bounds.Right - 1, bounds.Top, 1, bounds.Height);
        graphics.FillRectangle(innerLight, bounds.Left + 1, bounds.Top + 1, bounds.Width - 3, 1);
        graphics.FillRectangle(innerLight, bounds.Left + 1, bounds.Top + 1, 1, bounds.Height - 3);
        graphics.FillRectangle(innerDark, bounds.Left + 1, bounds.Bottom - 2, bounds.Width - 2, 1);
        graphics.FillRectangle(innerDark, bounds.Right - 2, bounds.Top + 1, 1, bounds.Height - 2);
    }

    /// <summary>The track's classic look: ControlLightLight and Control, dithered pixel by pixel.</summary>
    private static void DrawTrack(Graphics graphics, Rectangle track)
    {
        if (track.Width <= 0 || track.Height <= 0) return;

        using var light = new SolidBrush(SystemColors.ControlLightLight);
        using var face = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.Control));

        for (var y = track.Top; y < track.Bottom; y++)
        {
            for (var x = track.Left; x < track.Right; x++)
            {
                graphics.FillRectangle((x + y) % 2 == 0 ? face : light, x, y, 1, 1);
            }
        }
    }

    /// <summary>The thumb: a raised button face, sunken while it is being dragged.</summary>
    private static void DrawThumb(Graphics graphics, Rectangle thumb, bool pushed)
    {
        DrawClassicButton(graphics, thumb, pushed);
    }
}
