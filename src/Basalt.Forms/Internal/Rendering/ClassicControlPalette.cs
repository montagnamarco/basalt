using System.Drawing;

namespace System.Windows.Forms.Internal.Rendering;

internal static class ClassicControlPalette
{
    internal static Color Resolve(Color color)
    {
        if (OperatingSystem.IsWindows()) return color;

        // Keep custom RGB values and resolve only the named colors used by the classic frame.
        return color.ToKnownColor() switch
        {
            KnownColor.Control => Color.FromArgb(240, 240, 240),
            KnownColor.ControlDark => Color.FromArgb(160, 160, 160),
            KnownColor.ControlDarkDark => Color.FromArgb(105, 105, 105),
            KnownColor.ControlLight => Color.FromArgb(227, 227, 227),
            KnownColor.WindowFrame => Color.FromArgb(100, 100, 100),
            _ => color,
        };
    }
}
