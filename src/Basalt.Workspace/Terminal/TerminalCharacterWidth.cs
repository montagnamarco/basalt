using System.Globalization;

namespace Basalt.Workspace.Terminal;

/// <summary>
/// How many columns a character takes on a terminal: 0 for combining marks and joiners, 2 for East Asian wide
/// characters and emoji, 1 for the rest.
/// </summary>
/// <remarks>
/// .NET has no such table, and a program decides where to put the cursor by assuming one, so the ranges here are
/// the East Asian Wide and Fullwidth blocks plus the emoji blocks that default to emoji presentation. A character
/// in doubt counts as one column, which is what the terminals that lack a table do.
/// </remarks>
public static class TerminalCharacterWidth
{
    /// <summary>Inclusive ranges of code points that take two columns, sorted.</summary>
    private static readonly (int First, int Last)[] WideRanges =
    [
        (0x1100, 0x115F), (0x231A, 0x231B), (0x2329, 0x232A), (0x23E9, 0x23EC), (0x23F0, 0x23F0),
        (0x23F3, 0x23F3), (0x25FD, 0x25FE), (0x2614, 0x2615), (0x2648, 0x2653), (0x267F, 0x267F),
        (0x2693, 0x2693), (0x26A1, 0x26A1), (0x26AA, 0x26AB), (0x26BD, 0x26BE), (0x26C4, 0x26C5),
        (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA), (0x26F2, 0x26F3), (0x26F5, 0x26F5),
        (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B), (0x2728, 0x2728),
        (0x274C, 0x274C), (0x274E, 0x274E), (0x2753, 0x2755), (0x2757, 0x2757), (0x2795, 0x2797),
        (0x27B0, 0x27B0), (0x27BF, 0x27BF), (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55),
        (0x2E80, 0x303E), (0x3041, 0x33FF), (0x3400, 0x4DBF), (0x4E00, 0xA4CF), (0xA960, 0xA97F),
        (0xAC00, 0xD7A3), (0xF900, 0xFAFF), (0xFE10, 0xFE19), (0xFE30, 0xFE6F), (0xFF00, 0xFF60),
        (0xFFE0, 0xFFE6), (0x1F004, 0x1F004), (0x1F0CF, 0x1F0CF), (0x1F18E, 0x1F18E), (0x1F191, 0x1F19A),
        (0x1F200, 0x1F320), (0x1F32D, 0x1F335), (0x1F337, 0x1F37C), (0x1F37E, 0x1F393), (0x1F3A0, 0x1F3CA),
        (0x1F3CF, 0x1F3D3), (0x1F3E0, 0x1F3F0), (0x1F3F4, 0x1F3F4), (0x1F3F8, 0x1F43E), (0x1F440, 0x1F440),
        (0x1F442, 0x1F4FC), (0x1F4FF, 0x1F53D), (0x1F54B, 0x1F54E), (0x1F550, 0x1F567), (0x1F57A, 0x1F57A),
        (0x1F595, 0x1F596), (0x1F5A4, 0x1F5A4), (0x1F5FB, 0x1F64F), (0x1F680, 0x1F6C5), (0x1F6CC, 0x1F6CC),
        (0x1F6D0, 0x1F6D2), (0x1F6D5, 0x1F6D7), (0x1F6DC, 0x1F6DF), (0x1F6EB, 0x1F6EC), (0x1F6F4, 0x1F6FC),
        (0x1F7E0, 0x1F7EB), (0x1F7F0, 0x1F7F0), (0x1F90C, 0x1F93A), (0x1F93C, 0x1F945), (0x1F947, 0x1F9FF),
        (0x1FA70, 0x1FAFF), (0x20000, 0x2FFFD), (0x30000, 0x3FFFD)
    ];

    /// <summary>Zero-width joiner, which glues the emoji around it into one.</summary>
    public const int ZeroWidthJoiner = 0x200D;

    public static int Of(int codePoint)
    {
        if (codePoint < 0x20 || codePoint is >= 0x7F and < 0xA0) return 0;
        if (codePoint < 0x300) return 1;
        if (IsZeroWidth(codePoint)) return 0;

        return IsWide(codePoint) ? 2 : 1;
    }

    private static bool IsZeroWidth(int codePoint)
    {
        if (codePoint is ZeroWidthJoiner or 0x200B or 0x200C or 0x200E or 0x200F or 0x2060 or 0xFEFF) return true;
        if (codePoint is >= 0xFE00 and <= 0xFE0F) return true;
        if (codePoint is >= 0xE0100 and <= 0xE01EF) return true;
        if (codePoint is >= 0x1F3FB and <= 0x1F3FF) return true;

        var category = CharUnicodeInfo.GetUnicodeCategory(codePoint);

        return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format;
    }

    private static bool IsWide(int codePoint)
    {
        if (codePoint < WideRanges[0].First) return false;

        var low = 0;
        var high = WideRanges.Length - 1;

        while (low <= high)
        {
            var middle = (low + high) / 2;
            var (first, last) = WideRanges[middle];

            if (codePoint < first) high = middle - 1;
            else if (codePoint > last) low = middle + 1;
            else return true;
        }

        return false;
    }
}
