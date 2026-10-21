using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Basalt.Shell.Git;

/// <summary>
/// The colours the history graph is drawn in, taken from the theme.
/// </summary>
/// <remarks>
/// A fixed palette was right on one surface and muddy on the other. The lane
/// colours are the theme's own accent, success, warning and error colours plus
/// a blend of each neighbouring pair, so they follow the light, dark and high
/// contrast themes, and a lane keeps one hue for its whole length.
/// </remarks>
internal sealed class HistoryGraphPalette
{
    private HistoryGraphPalette(
        Color background,
        Color text,
        Color secondaryText,
        Color hover,
        Color activeSelection,
        Color activeSelectionText,
        Color inactiveSelection,
        Color accent,
        Color[] lanes)
    {
        Background = background;
        Text = text;
        SecondaryText = secondaryText;
        Hover = hover;
        ActiveSelection = activeSelection;
        ActiveSelectionText = activeSelectionText;
        InactiveSelection = inactiveSelection;
        Accent = accent;
        Lanes = lanes;
    }

    public Color Background { get; }
    public Color Text { get; }
    public Color SecondaryText { get; }
    public Color Hover { get; }
    public Color ActiveSelection { get; }
    public Color ActiveSelectionText { get; }
    public Color InactiveSelection { get; }

    /// <summary>The colour of the current branch's label.</summary>
    public Color Accent { get; }

    public IReadOnlyList<Color> Lanes { get; }

    /// <summary>The colour of a line of descent, repeating once the palette runs out.</summary>
    public Color LaneColour(int colour) => Lanes[colour % Lanes.Count];

    /// <summary>Reads the palette the control would be themed with right now.</summary>
    public static HistoryGraphPalette For(Control owner)
    {
        var variant = owner.ActualThemeVariant;

        Color Token(string key, Color fallback) =>
            owner.TryFindResource(key, variant, out var found) && found is Color colour
                ? colour
                : fallback;

        var accent = Token("FocusBorder", Color.FromRgb(0x00, 0x78, 0xD4));
        var success = Token("SuccessForeground", Color.FromRgb(0x3F, 0xB9, 0x50));
        var warning = Token("WarningForeground", Color.FromRgb(0xD2, 0x99, 0x22));
        var error = Token("ErrorForeground", Color.FromRgb(0xF8, 0x51, 0x49));

        Color[] lanes =
        [
            accent,
            success,
            warning,
            error,
            Blend(accent, error),
            Blend(accent, success),
            Blend(warning, error),
            Blend(success, warning)
        ];

        return new HistoryGraphPalette(
            Token("EditorBackground", Colors.White),
            Token("EditorForeground", Colors.Black),
            Token("DescriptionForeground", Colors.Gray),
            Token("ListHoverBackground", Color.FromRgb(0xE8, 0xE8, 0xE8)),
            Token("ListActiveSelectionBackground", accent),
            Token("ListActiveSelectionForeground", Colors.White),
            Token("ListInactiveSelectionBackground", Color.FromRgb(0xE4, 0xE6, 0xF1)),
            accent,
            lanes);
    }

    private static Color Blend(Color first, Color second) => Color.FromRgb(
        (byte)((first.R + second.R) / 2),
        (byte)((first.G + second.G) / 2),
        (byte)((first.B + second.B) / 2));
}
