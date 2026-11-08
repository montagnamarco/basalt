namespace System.Drawing;

public sealed partial class Graphics
{
    /// <summary>Draws the icon at its native size at the specified position.</summary>
    public void DrawIcon(Icon icon, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(icon);

        DrawIcon(icon, new Rectangle(x, y, icon.Width, icon.Height));
    }

    /// <summary>The icon's chosen image, scaled to the rectangle.</summary>
    public void DrawIcon(Icon icon, Rectangle targetRect)
    {
        ArgumentNullException.ThrowIfNull(icon);

        DrawPixels(icon.Pixels, Corners(targetRect), new RectangleF(0, 0, icon.Width, icon.Height), null);
    }

    /// <summary>The icon at its own size, cut to the rectangle when larger.</summary>
    public void DrawIconUnstretched(Icon icon, Rectangle targetRect)
    {
        ArgumentNullException.ThrowIfNull(icon);

        var width = Math.Min(targetRect.Width, icon.Width);
        var height = Math.Min(targetRect.Height, icon.Height);

        if (width <= 0 || height <= 0) return;

        DrawPixels(icon.Pixels, Corners(new RectangleF(targetRect.X, targetRect.Y, width, height)), new RectangleF(0, 0, width, height), null);
    }
}
