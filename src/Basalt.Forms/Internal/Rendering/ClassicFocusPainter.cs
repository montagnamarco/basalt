using System.Drawing;

namespace System.Windows.Forms.Internal.Rendering;

internal static class ClassicFocusPainter
{
    internal static void Draw(Graphics graphics, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        using var brush = new SolidBrush(SystemColors.ControlText);
        for (var column = bounds.Left; column < bounds.Right; column++)
        {
            if ((column + bounds.Top) % 2 == 0) graphics.FillRectangle(brush, column, bounds.Top, 1, 1);
            if ((column + bounds.Bottom - 1) % 2 == 0) graphics.FillRectangle(brush, column, bounds.Bottom - 1, 1, 1);
        }

        for (var row = bounds.Top + 1; row < bounds.Bottom - 1; row++)
        {
            if ((bounds.Left + row) % 2 == 0) graphics.FillRectangle(brush, bounds.Left, row, 1, 1);
            if ((bounds.Right - 1 + row) % 2 == 0) graphics.FillRectangle(brush, bounds.Right - 1, row, 1, 1);
        }
    }
}
