namespace Basalt.Workspace.Ai.Copilot;

/// <summary>A zero-based line and a zero-based UTF-16 column, as the Language Server Protocol counts.</summary>
public readonly record struct LspPosition(int Line, int Character);

/// <summary>A span between two positions; the end is exclusive.</summary>
public readonly record struct LspRange(LspPosition Start, LspPosition End);

/// <summary>One incremental edit of a document, in the protocol's terms.</summary>
public sealed record LspTextChange(LspRange Range, string Text);

/// <summary>
/// The one place offsets and protocol positions are converted.
///
/// A .NET string and an LSP column are both counted in UTF-16 code units, so
/// an offset is already the right unit: a character outside the Basic
/// Multilingual Plane is two units in both, and a tab is one. What differs is
/// the line structure: LSP ends a line at <c>\n</c>, <c>\r\n</c> or a lone
/// <c>\r</c>, and a column past the end of a line means the end of that line.
/// An offset between the <c>\r</c> and the <c>\n</c> of a pair is therefore
/// the end of its line, never the start of the next.
/// </summary>
public static class LspPositions
{
    /// <summary>The position of an offset in <paramref name="text"/>.</summary>
    public static LspPosition ToPosition(string text, int offset)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, text.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        var line = 0;
        var lineStart = 0;
        var index = 0;

        while (index < offset)
        {
            var next = LineBreakLength(text, index);

            if (next == 0)
            {
                index++;
                continue;
            }

            // An offset inside "\r\n" stays on its line: the pair is one break.
            if (index + next > offset) break;

            line++;
            index += next;
            lineStart = index;
        }

        return new LspPosition(line, Math.Min(offset, LineContentEnd(text, lineStart)) - lineStart);
    }

    /// <summary>
    /// The offset of a position; a column past the end of its line, or a line
    /// past the end of the text, is clamped as the protocol prescribes.
    /// </summary>
    public static int ToOffset(string text, LspPosition position)
    {
        var lineStart = StartOfLine(text, position.Line);
        var contentEnd = LineContentEnd(text, lineStart);

        return lineStart + Math.Clamp(position.Character, 0, contentEnd - lineStart);
    }

    /// <summary>
    /// The single edit that turns <paramref name="before"/> into <paramref name="after"/>,
    /// or null when they are the same.
    /// </summary>
    /// <remarks>
    /// The common start and end are kept and only the middle is sent, which is
    /// what an incremental server expects of a typed character. The edges are
    /// pulled outwards so they never fall between a <c>\r</c> and its <c>\n</c>
    /// or inside a surrogate pair, which have no position of their own.
    /// </remarks>
    public static LspTextChange? Diff(string before, string after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal)) return null;

        var limit = Math.Min(before.Length, after.Length);
        var prefix = 0;

        while (prefix < limit && before[prefix] == after[prefix]) prefix++;

        var suffix = 0;

        while (suffix < limit - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;

        while (prefix > 0 && !IsBoundary(before, prefix)) prefix--;

        while (suffix > 0 && !IsBoundary(before, before.Length - suffix)) suffix--;

        var start = ToPosition(before, prefix);
        var end = ToPosition(before, before.Length - suffix);

        return new LspTextChange(new LspRange(start, end), after.Substring(prefix, after.Length - suffix - prefix));
    }

    private static bool IsBoundary(string text, int offset)
    {
        if (offset <= 0 || offset >= text.Length) return true;

        var splitsPair = text[offset - 1] == '\r' && text[offset] == '\n';
        var splitsSurrogates = char.IsHighSurrogate(text[offset - 1]) && char.IsLowSurrogate(text[offset]);

        return !splitsPair && !splitsSurrogates;
    }

    private static int StartOfLine(string text, int line)
    {
        var index = 0;

        for (var current = 0; current < line; current++)
        {
            while (index < text.Length && LineBreakLength(text, index) == 0) index++;

            // Past the last line: the end of the text, so the clamp lands there.
            if (index >= text.Length) return text.Length;

            index += LineBreakLength(text, index);
        }

        return index;
    }

    private static int LineContentEnd(string text, int lineStart)
    {
        var index = lineStart;

        while (index < text.Length && LineBreakLength(text, index) == 0) index++;

        return index;
    }

    private static int LineBreakLength(string text, int index) =>
        text[index] switch
        {
            '\n' => 1,
            '\r' => index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1,
            _ => 0
        };
}
