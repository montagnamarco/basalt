using Avalonia.Controls;
using Avalonia.Media;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>
/// The colours a terminal is drawn with: the theme's editor colours for the defaults and the selection, and a
/// sixteen-colour palette that reads on the theme's background, so that "white" text is still legible on a light
/// theme and "black" on a dark one.
/// </summary>
internal sealed class TerminalPalette
{
    // The VS Code dark palette, which programs written for dark terminals are tuned against, with bright black lightened
    // so that the grey programs use for secondary text stays readable on the darker themes.
    private static readonly Color[] DarkAnsi =
    [
        Color.FromRgb(0x00, 0x00, 0x00), Color.FromRgb(0xCD, 0x31, 0x31), Color.FromRgb(0x0D, 0xBC, 0x79),
        Color.FromRgb(0xE5, 0xE5, 0x10), Color.FromRgb(0x24, 0x72, 0xC8), Color.FromRgb(0xBC, 0x3F, 0xBC),
        Color.FromRgb(0x11, 0xA8, 0xCD), Color.FromRgb(0xE5, 0xE5, 0xE5), Color.FromRgb(0x7F, 0x7F, 0x7F),
        Color.FromRgb(0xF1, 0x4C, 0x4C), Color.FromRgb(0x23, 0xD1, 0x8B), Color.FromRgb(0xF5, 0xF5, 0x43),
        Color.FromRgb(0x3B, 0x8E, 0xEA), Color.FromRgb(0xD6, 0x70, 0xD6), Color.FromRgb(0x29, 0xB8, 0xDB),
        Color.FromRgb(0xFF, 0xFF, 0xFF)
    ];

    // The VS Code light palette: yellow and white are darkened, since the usual ones vanish on white.
    private static readonly Color[] LightAnsi =
    [
        Color.FromRgb(0x00, 0x00, 0x00), Color.FromRgb(0xCD, 0x31, 0x31), Color.FromRgb(0x00, 0x8A, 0x00),
        Color.FromRgb(0x7A, 0x7D, 0x00), Color.FromRgb(0x04, 0x51, 0xA5), Color.FromRgb(0xBC, 0x05, 0xBC),
        Color.FromRgb(0x05, 0x98, 0xBC), Color.FromRgb(0x55, 0x55, 0x55), Color.FromRgb(0x66, 0x66, 0x66),
        Color.FromRgb(0xCD, 0x31, 0x31), Color.FromRgb(0x14, 0x7A, 0x14), Color.FromRgb(0x8C, 0x90, 0x00),
        Color.FromRgb(0x04, 0x51, 0xA5), Color.FromRgb(0xBC, 0x05, 0xBC), Color.FromRgb(0x05, 0x98, 0xBC),
        Color.FromRgb(0x3A, 0x3A, 0x3A)
    ];

    private static readonly int[] CubeLevels = [0, 95, 135, 175, 215, 255];

    private readonly Color[] _ansi;

    public TerminalPalette(
        Color background,
        Color foreground,
        Color selectionBackground,
        Color selectionForeground)
    {
        Background = background;
        Foreground = foreground;
        SelectionBackground = selectionBackground;
        SelectionForeground = selectionForeground;
        _ansi = Luminance(background) < 0.5 ? DarkAnsi : LightAnsi;
    }

    public Color Background { get; }

    public Color Foreground { get; }

    public Color SelectionBackground { get; }

    public Color SelectionForeground { get; }

    /// <summary>Reads the palette the control would be themed with right now.</summary>
    public static TerminalPalette For(Control owner)
    {
        Color Token(string key, Color fallback) =>
            owner.TryFindResource(key, owner.ActualThemeVariant, out var found) && found is Color color
                ? color
                : fallback;

        return new TerminalPalette(
            Token("EditorBackground", Colors.White),
            Token("EditorForeground", Colors.Black),
            Token("ListActiveSelectionBackground", Color.FromRgb(0x00, 0x60, 0xC0)),
            Token("ListActiveSelectionForeground", Colors.White));
    }

    /// <summary>The colour a program asked for, or the theme's own when it asked for the default.</summary>
    public Color Resolve(TerminalColor color, bool foreground)
    {
        switch (color.Kind)
        {
            case TerminalColorKind.Indexed:
                return Indexed(color.Value);

            case TerminalColorKind.Rgb:
                return Color.FromRgb((byte)(color.Value >> 16), (byte)(color.Value >> 8), (byte)color.Value);

            default:
                return foreground ? Foreground : Background;
        }
    }

    /// <summary>The colour of faint text: halfway to the background, which stays legible without competing.</summary>
    public Color Faint(Color color) => Blend(color, Background, 0.5);

    /// <summary>The colour a given fraction of the way from one colour to another.</summary>
    public static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    private Color Indexed(int index)
    {
        if (index < 16) return _ansi[index];

        if (index >= 232)
        {
            var level = (byte)(8 + (index - 232) * 10);

            return Color.FromRgb(level, level, level);
        }

        var cube = index - 16;

        return Color.FromRgb(
            (byte)CubeLevels[cube / 36],
            (byte)CubeLevels[cube / 6 % 6],
            (byte)CubeLevels[cube % 6]);
    }

    private static double Luminance(Color color) => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;
}
