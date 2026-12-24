using System.Text.Json.Nodes;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>
/// Turns the ways a caller names a place in a file into an offset.
///
/// Models count columns badly but quote text well, so a place can be given as
/// a line and the symbol on it instead of a line and a column.
/// </summary>
internal static class TextPosition
{
    public static JsonObject Schema(params (string Name, JsonObject Schema)[] more) => Tools.Schema.Object(
        [Tools.Schema.Path(),
         ("line", Tools.Schema.Integer("Line, 1-based.")),
         ("symbol", Tools.Schema.Text("Name on that line; the easy way to say where. Its first whole-word use counts.")),
         ("column", Tools.Schema.Integer("Column, 1-based, instead of symbol.")),
         .. more],
        "path", "line");

    public static int Find(string text, ToolArguments arguments)
    {
        var line = arguments.Integer("line");
        var (start, length) = LineSpan(text, line);

        if (arguments.OptionalText("symbol") is { } symbol)
        {
            var at = FindWord(text.AsSpan(start, length), symbol);

            return at >= 0
                ? start + at
                : throw new AiToolException($"'{symbol}' is not on line {line}, which reads: {text.Substring(start, length).Trim()}");
        }

        var column = arguments.OptionalInteger("column")
            ?? throw new AiToolException("Give symbol or column.");

        return column >= 1 && column <= length + 1
            ? start + column - 1
            : throw new AiToolException($"Line {line} has columns 1 to {length + 1}.");
    }

    /// <summary>The whole lines from one to another, without the last line's ending or outer blanks.</summary>
    public static (int Start, int Length) FindLines(string text, int firstLine, int lastLine)
    {
        if (lastLine < firstLine) throw new AiToolException("end_line is before start_line.");

        var start = LineSpan(text, firstLine).Start;
        var last = LineSpan(text, lastLine);
        var end = last.Start + last.Length;

        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;

        return start < end ? (start, end - start) : throw new AiToolException("The lines are blank.");
    }

    /// <summary>An expression quoted from a line.</summary>
    public static (int Start, int Length) FindExpression(string text, int line, string expression)
    {
        var (start, length) = LineSpan(text, line);
        var content = text.AsSpan(start, length);
        var at = content.IndexOf(expression, StringComparison.Ordinal);

        if (at < 0) throw new AiToolException($"'{expression}' is not on line {line}, which reads: {content.Trim()}");

        return (start + at, expression.Length);
    }

    public static string WordBefore(string text, int position)
    {
        var start = position;
        while (start > 0 && IsWordCharacter(text[start - 1])) start--;

        return text[start..position];
    }

    private static (int Start, int Length) LineSpan(string text, int line)
    {
        if (line < 1) throw new AiToolException("Lines are counted from 1.");

        var start = 0;

        for (var current = 1; current < line; current++)
        {
            var ending = text.IndexOf('\n', start);
            if (ending < 0) throw new AiToolException($"The file has {current} lines.");

            start = ending + 1;
        }

        var end = text.IndexOf('\n', start);
        if (end < 0) end = text.Length;
        if (end > start && text[end - 1] == '\r') end--;

        return (start, end - start);
    }

    /// <summary>The first use of a name that is not part of a longer one; Visual Basic ignores case.</summary>
    private static int FindWord(ReadOnlySpan<char> line, string word)
    {
        for (var from = 0; from + word.Length <= line.Length; from++)
        {
            if (!line[from..].StartsWith(word, StringComparison.OrdinalIgnoreCase)) continue;

            var end = from + word.Length;
            var startsClean = from == 0 || !IsWordCharacter(line[from - 1]);
            var endsClean = end == line.Length || !IsWordCharacter(line[end]);

            if (startsClean && endsClean) return from;
        }

        return -1;
    }

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';
}
