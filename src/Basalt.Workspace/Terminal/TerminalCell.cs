using System.Text;

namespace Basalt.Workspace.Terminal;

/// <summary>How a <see cref="TerminalColor"/> is to be read.</summary>
public enum TerminalColorKind : byte
{
    /// <summary>The terminal's own foreground or background, which the theme decides.</summary>
    Default,

    /// <summary>An entry of the 256-colour palette; 0 to 15 are the sixteen named colours.</summary>
    Indexed,

    /// <summary>A direct red, green and blue colour.</summary>
    Rgb
}

/// <summary>A colour as a program asked for it: not resolved yet, so the theme can still decide what it looks like.</summary>
public readonly record struct TerminalColor
{
    private readonly int _packed;

    private TerminalColor(TerminalColorKind kind, int value) => _packed = ((int)kind << 24) | (value & 0xFFFFFF);

    /// <summary>The terminal's default colour.</summary>
    public static TerminalColor Default => default;

    public TerminalColorKind Kind => (TerminalColorKind)(_packed >>> 24);

    /// <summary>The palette index for an indexed colour, or 0xRRGGBB for a direct one.</summary>
    public int Value => _packed & 0xFFFFFF;

    public static TerminalColor FromIndex(int index) => new(TerminalColorKind.Indexed, Math.Clamp(index, 0, 255));

    public static TerminalColor FromRgb(int red, int green, int blue) => new(
        TerminalColorKind.Rgb,
        (Math.Clamp(red, 0, 255) << 16) | (Math.Clamp(green, 0, 255) << 8) | Math.Clamp(blue, 0, 255));
}

/// <summary>The text attributes a program can switch on.</summary>
[Flags]
public enum TerminalAttributes : ushort
{
    None = 0,
    Bold = 1,
    Dim = 2,
    Italic = 4,
    Underline = 8,
    Inverse = 16,
    Strikethrough = 32,
    Hidden = 64
}

/// <summary>The colours and attributes a cell is drawn with.</summary>
public readonly record struct TerminalStyle(TerminalColor Foreground, TerminalColor Background, TerminalAttributes Attributes)
{
    public bool Has(TerminalAttributes attribute) => (Attributes & attribute) != 0;
}

/// <summary>How a cell sits among its neighbours.</summary>
public enum TerminalCellSpan : byte
{
    /// <summary>An ordinary cell, one column wide. The default, so a fresh array is a blank grid.</summary>
    Single,

    /// <summary>The first half of a wide character, which covers this cell and the next.</summary>
    WideHead,

    /// <summary>The second half of a wide character, which draws nothing of its own.</summary>
    WideTail
}

/// <summary>One cell of the grid: a character (or a cluster, for an emoji sequence) and how it is drawn.</summary>
public struct TerminalCell
{
    /// <summary>The first code point; 0 for a cell nothing was written to.</summary>
    public int CodePoint;

    /// <summary>
    /// The whole text of the cell when it holds more than one code point: a base character with its combining
    /// marks, or an emoji joined from several. Null for the usual single code point.
    /// </summary>
    public string? Cluster;

    public TerminalCellSpan Span;

    public TerminalStyle Style;

    /// <summary>One-based index of the hyperlink the cell belongs to, or 0 for none.</summary>
    public int Link;

    /// <summary>Columns the cell covers: 1, or 2 for the first half of a wide character. 0 for its second half.</summary>
    public readonly int Width => Span switch
    {
        TerminalCellSpan.WideHead => 2,
        TerminalCellSpan.WideTail => 0,
        _ => 1
    };

    /// <summary>True for a cell nothing was written to (it can still carry a background colour).</summary>
    public readonly bool IsEmpty => CodePoint == 0 && Span == TerminalCellSpan.Single;

    /// <summary>The cell's text, a space for an empty cell. The second half of a wide character has none.</summary>
    public readonly string Text
    {
        get
        {
            if (Span == TerminalCellSpan.WideTail) return "";
            if (Cluster is not null) return Cluster;
            if (CodePoint == 0) return " ";
            return char.ConvertFromUtf32(CodePoint);
        }
    }

    internal static TerminalCell Blank(TerminalStyle style) => new() { Style = style };

    /// <summary>Appends the cell's text to a builder, as the clipboard wants it.</summary>
    internal readonly void AppendTo(StringBuilder builder)
    {
        if (Span == TerminalCellSpan.WideTail) return;

        if (Cluster is not null)
        {
            builder.Append(Cluster);
            return;
        }

        if (CodePoint == 0) builder.Append(' ');
        else builder.Append(char.ConvertFromUtf32(CodePoint));
    }
}
