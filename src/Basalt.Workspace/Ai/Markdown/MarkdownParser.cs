using System.Text;

namespace Basalt.Workspace.Ai.Markdown;

/// <summary>
/// Reads the Markdown an assistant writes.
///
/// Written for a reply that is still arriving: an unclosed fence, a table without
/// its rows yet and a list cut off mid-item are all ordinary input, and every one
/// reads as what it will become. Nothing here runs or fetches anything, and the
/// work is linear in the size of the text: nesting is bounded, and every line is
/// read a fixed number of times.
/// </summary>
public static class MarkdownParser
{
    /// <summary>How deep lists and quotes may nest; deeper ones are read as plain text.</summary>
    internal const int MaxNesting = 8;

    private const int MaxTableColumns = 32;

    public static MarkdownDocument Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new MarkdownDocument([]);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        return new MarkdownDocument(ReadBlocks(lines, 0, keepSource: true));
    }

    private static List<MarkdownBlockNode> ReadBlocks(IReadOnlyList<string> lines, int depth, bool keepSource)
    {
        var blocks = new List<MarkdownBlockNode>();
        var index = 0;

        while (index < lines.Count)
        {
            if (IsBlank(lines[index]))
            {
                index++;
                continue;
            }

            var start = index;
            var block = ReadBlock(lines, ref index, depth);

            if (keepSource) block = block with { Source = Join(lines, start, index) };

            blocks.Add(block);
        }

        return blocks;
    }

    private static MarkdownBlockNode ReadBlock(IReadOnlyList<string> lines, ref int index, int depth)
    {
        var line = lines[index];

        if (TryOpenFence(line, out var fence)) return ReadFence(lines, ref index, fence);

        if (TryReadHeading(line, out var heading))
        {
            index++;
            return heading;
        }

        if (IsRule(line))
        {
            index++;
            return new MarkdownRule();
        }

        if (depth < MaxNesting && IsQuoteStart(line)) return ReadQuote(lines, ref index, depth);

        if (depth < MaxNesting && TryReadListMarker(line, out _)) return ReadList(lines, ref index, depth);

        if (IsTableStart(lines, index)) return ReadTable(lines, ref index);

        return ReadParagraph(lines, ref index);
    }

    // Fenced code

    private readonly record struct Fence(int Indent, char Character, int Length, string Language);

    private static bool TryOpenFence(string line, out Fence fence)
    {
        fence = default;

        var indent = LeadingSpaces(line);

        if (indent > 3 || indent >= line.Length) return false;

        var character = line[indent];

        if (character is not ('`' or '~')) return false;

        var length = RunLength(line, indent, character);

        if (length < 3) return false;

        var info = line[(indent + length)..].Trim();

        // A backtick fence cannot carry a backtick in its info string, which is
        // what keeps ```code``` on one line from opening a block.
        if (character == '`' && info.Contains('`')) return false;

        var language = info.Split([' ', '\t', '{'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        fence = new Fence(indent, character, length, language.Trim('.', '}').ToLowerInvariant());

        return true;
    }

    private static bool ClosesFence(string line, Fence fence)
    {
        var indent = LeadingSpaces(line);

        if (indent > 3 || indent >= line.Length || line[indent] != fence.Character) return false;

        var length = RunLength(line, indent, fence.Character);

        return length >= fence.Length && IsBlank(line[(indent + length)..]);
    }

    private static MarkdownCodeBlock ReadFence(IReadOnlyList<string> lines, ref int index, Fence fence)
    {
        var code = new List<string>();
        var closed = false;

        index++;

        while (index < lines.Count)
        {
            var line = lines[index];
            index++;

            if (ClosesFence(line, fence))
            {
                closed = true;
                break;
            }

            code.Add(StripSpaces(line, fence.Indent));
        }

        // The closing fence arrives a character at a time: "``" at the end of an
        // open block is the fence being typed, not code.
        if (!closed && code.Count > 0 && IsPartialFence(code[^1], fence.Character)) code.RemoveAt(code.Count - 1);

        return new MarkdownCodeBlock(fence.Language, string.Join('\n', code), closed);
    }

    private static bool IsPartialFence(string line, char character)
    {
        var trimmed = line.Trim();

        return trimmed.Length is 1 or 2 && trimmed.All(c => c == character);
    }

    // Headings, rules and quotes

    private static bool TryReadHeading(string line, out MarkdownHeading heading)
    {
        heading = null!;

        var indent = LeadingSpaces(line);

        if (indent > 3 || indent >= line.Length || line[indent] != '#') return false;

        var level = RunLength(line, indent, '#');

        if (level > 6) return false;

        var after = indent + level;

        if (after < line.Length && line[after] is not (' ' or '\t')) return false;

        var content = line[after..].Trim();
        var closing = content.Length;

        while (closing > 0 && content[closing - 1] == '#') closing--;

        // A trailing run of # is a closing sequence only when a space precedes it.
        if (closing == 0 || content[closing - 1] is ' ' or '\t') content = content[..closing].TrimEnd();

        heading = new MarkdownHeading(level, MarkdownInlineParser.Parse(content));

        return true;
    }

    private static bool IsRule(string line)
    {
        var indent = LeadingSpaces(line);

        if (indent > 3 || indent >= line.Length) return false;

        var character = line[indent];

        if (character is not ('-' or '*' or '_')) return false;

        var count = 0;

        for (var position = indent; position < line.Length; position++)
        {
            if (line[position] == character) count++;
            else if (line[position] is not (' ' or '\t')) return false;
        }

        return count >= 3;
    }

    private static bool IsQuoteStart(string line)
    {
        var indent = LeadingSpaces(line);

        return indent <= 3 && indent < line.Length && line[indent] == '>';
    }

    private static MarkdownQuote ReadQuote(IReadOnlyList<string> lines, ref int index, int depth)
    {
        var inner = new List<string>();

        while (index < lines.Count)
        {
            var line = lines[index];

            if (IsQuoteStart(line))
            {
                inner.Add(StripQuoteMarker(line));
            }
            else if (!IsBlank(line) && inner.Count > 0 && !IsBlank(inner[^1]) && !StartsBlock(line) && !InterruptsParagraph(line))
            {
                // Lazy continuation: a line of the paragraph the quote is in.
                inner.Add(line);
            }
            else
            {
                break;
            }

            index++;
        }

        return new MarkdownQuote(ReadBlocks(inner, depth + 1, keepSource: false));
    }

    private static string StripQuoteMarker(string line)
    {
        var position = LeadingSpaces(line) + 1;

        if (position < line.Length && line[position] == ' ') position++;

        return position >= line.Length ? "" : line[position..];
    }

    // Lists

    private readonly record struct ListMarker(int Indent, bool IsOrdered, int Number, int ContentOffset);

    private static bool TryReadListMarker(string line, out ListMarker marker)
    {
        marker = default;

        var indent = LeadingSpaces(line);

        if (indent > 3 || indent >= line.Length) return false;

        var position = indent;
        var number = 0;
        var ordered = false;

        if (line[position] is '-' or '*' or '+')
        {
            position++;
        }
        else if (char.IsAsciiDigit(line[position]))
        {
            var digitsEnd = position;

            while (digitsEnd < line.Length && char.IsAsciiDigit(line[digitsEnd])) digitsEnd++;

            if (digitsEnd - position > 9 || digitsEnd >= line.Length || line[digitsEnd] is not ('.' or ')')) return false;

            number = int.Parse(line.AsSpan(position, digitsEnd - position));
            ordered = true;
            position = digitsEnd + 1;
        }
        else
        {
            return false;
        }

        if (position >= line.Length || line[position] is not (' ' or '\t')) return false;

        var spaces = 0;

        while (position + spaces < line.Length && line[position + spaces] is ' ' or '\t') spaces++;

        var isEmptyItem = position + spaces >= line.Length;

        // Five or more spaces after the marker is code inside the item, which
        // the item's own first line takes as one space.
        var offset = isEmptyItem || spaces >= 5 ? position + 1 : position + spaces;

        marker = new ListMarker(indent, ordered, number, offset);

        return true;
    }

    private static MarkdownList ReadList(IReadOnlyList<string> lines, ref int index, int depth)
    {
        TryReadListMarker(lines[index], out var first);

        var items = new List<MarkdownListItem>();

        while (true)
        {
            TryReadListMarker(lines[index], out var marker);
            items.Add(ReadListItem(lines, ref index, marker, depth));

            // Blank lines between items do not end the list; anything else that is
            // not another item does.
            var next = index;

            while (next < lines.Count && IsBlank(lines[next])) next++;

            if (next >= lines.Count) break;

            if (!TryReadListMarker(lines[next], out var following) || following.IsOrdered != first.IsOrdered) break;

            index = next;
        }

        return new MarkdownList(first.IsOrdered, first.IsOrdered ? first.Number : 1, items);
    }

    private static MarkdownListItem ReadListItem(IReadOnlyList<string> lines, ref int index, ListMarker marker, int depth)
    {
        var first = lines[index];
        var content = new List<string> { marker.ContentOffset >= first.Length ? "" : first[marker.ContentOffset..] };
        var insideFence = TryOpenFence(content[0], out var fence);
        var pendingBlanks = 0;

        index++;

        while (index < lines.Count)
        {
            var line = lines[index];

            // A fence swallows everything up to its closing line, whatever the
            // indentation: code in a list item is often not indented with it.
            if (insideFence)
            {
                content.Add(StripSpaces(line, marker.ContentOffset));
                insideFence = !ClosesFence(content[^1], fence);
                index++;
                continue;
            }

            if (IsBlank(line))
            {
                pendingBlanks++;
                index++;
                continue;
            }

            var indent = LeadingSpaces(line);
            var isSibling = TryReadListMarker(line, out var other) && other.IsOrdered == marker.IsOrdered;
            var belongs = indent >= marker.ContentOffset || (indent > marker.Indent && !isSibling);

            if (!belongs && !(pendingBlanks == 0 && IsLazyContinuation(line, content[^1]))) break;

            for (; pendingBlanks > 0; pendingBlanks--) content.Add("");

            var stripped = belongs ? StripSpaces(line, Math.Min(marker.ContentOffset, indent)) : line.TrimStart();

            content.Add(stripped);
            insideFence = TryOpenFence(stripped, out fence);
            index++;
        }

        // The blank lines that trailed the item belong to what follows it.
        index -= pendingBlanks;

        return BuildItem(content, depth);
    }

    private static bool IsLazyContinuation(string line, string previous) =>
        !IsBlank(previous) && !StartsBlock(line) && !TryReadListMarker(line, out _);

    private static MarkdownListItem BuildItem(List<string> content, int depth)
    {
        bool? isChecked = null;
        var firstLine = content[0];

        var isTask = firstLine.Length >= 3
            && firstLine[0] == '['
            && firstLine[2] == ']'
            && firstLine[1] is ' ' or 'x' or 'X'
            && (firstLine.Length == 3 || firstLine[3] is ' ' or '\t');

        if (isTask)
        {
            isChecked = firstLine[1] != ' ';
            content[0] = firstLine[3..].TrimStart();
        }

        return new MarkdownListItem(isChecked, ReadBlocks(content, depth + 1, keepSource: false));
    }

    // Tables

    private static bool IsTableStart(IReadOnlyList<string> lines, int index)
    {
        if (index + 1 >= lines.Count || !lines[index].Contains('|') || !lines[index + 1].Contains('-')) return false;

        var header = SplitRow(lines[index]);
        var delimiter = SplitRow(lines[index + 1]);

        return header.Count > 0
            && header.Count <= MaxTableColumns
            && delimiter.Count == header.Count
            && delimiter.All(IsDelimiterCell);
    }

    private static bool IsDelimiterCell(string cell)
    {
        var dashes = cell.Trim(':');

        return dashes.Length > 0 && dashes.All(c => c == '-') && cell.Length - dashes.Length <= 2;
    }

    private static MarkdownTable ReadTable(IReadOnlyList<string> lines, ref int index)
    {
        var header = SplitRow(lines[index]);
        var alignments = SplitRow(lines[index + 1]).Select(AlignmentOf).ToList();
        var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInlineNode>>>();

        index += 2;

        while (index < lines.Count && !IsBlank(lines[index]) && lines[index].Contains('|') && !StartsBlock(lines[index]))
        {
            var cells = SplitRow(lines[index]);

            rows.Add([.. Enumerable.Range(0, header.Count)
                .Select(column => MarkdownInlineParser.Parse(column < cells.Count ? cells[column] : ""))]);

            index++;
        }

        return new MarkdownTable(
            alignments,
            [.. header.Select(MarkdownInlineParser.Parse)],
            rows);
    }

    private static MarkdownAlignment AlignmentOf(string cell)
    {
        var left = cell.StartsWith(':');
        var right = cell.EndsWith(':');

        if (left && right) return MarkdownAlignment.Center;

        if (right) return MarkdownAlignment.Right;

        return left ? MarkdownAlignment.Left : MarkdownAlignment.None;
    }

    /// <summary>The cells of a row: split at the pipes that are not escaped, without the pipes at its edges.</summary>
    private static List<string> SplitRow(string line)
    {
        var text = line.Trim();
        var cells = new List<string>();
        var cell = new StringBuilder();

        for (var position = 0; position < text.Length; position++)
        {
            var character = text[position];

            if (character == '\\' && position + 1 < text.Length && text[position + 1] == '|')
            {
                cell.Append('|');
                position++;
            }
            else if (character == '|')
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else
            {
                cell.Append(character);
            }

            if (cells.Count > MaxTableColumns) return [];
        }

        cells.Add(cell.ToString().Trim());

        if (text.StartsWith('|')) cells.RemoveAt(0);

        if (text.EndsWith('|') && !text.EndsWith("\\|", StringComparison.Ordinal) && cells.Count > 0)
            cells.RemoveAt(cells.Count - 1);

        return cells;
    }

    // Paragraphs

    private static MarkdownParagraph ReadParagraph(IReadOnlyList<string> lines, ref int index)
    {
        var text = new StringBuilder();
        var start = index;

        while (index < lines.Count)
        {
            var line = lines[index];

            if (IsBlank(line)) break;

            if (index > start && (StartsBlock(line) || InterruptsParagraph(line) || IsTableStart(lines, index))) break;

            if (index > start) text.Append('\n');

            text.Append(line.TrimStart());
            index++;
        }

        return new MarkdownParagraph(MarkdownInlineParser.Parse(text.ToString()));
    }

    /// <summary>Whether a line begins a block of its own, which a paragraph or a quote's lazy line stops for.</summary>
    private static bool StartsBlock(string line) =>
        TryOpenFence(line, out _) || TryReadHeading(line, out _) || IsRule(line) || IsQuoteStart(line);

    /// <summary>A list item interrupts a paragraph, except an ordered one that does not start at 1.</summary>
    private static bool InterruptsParagraph(string line) =>
        TryReadListMarker(line, out var marker) && (!marker.IsOrdered || marker.Number == 1);

    // Lines

    private static bool IsBlank(string line) => line.AsSpan().Trim().IsEmpty;

    /// <summary>Columns of leading space; a tab counts as four.</summary>
    private static int LeadingSpaces(string line)
    {
        var width = 0;

        foreach (var character in line)
        {
            if (character == ' ') width++;
            else if (character == '\t') width += 4;
            else break;
        }

        return width;
    }

    private static int RunLength(string line, int start, char character)
    {
        var end = start;

        while (end < line.Length && line[end] == character) end++;

        return end - start;
    }

    /// <summary>Removes up to <paramref name="columns"/> columns of leading space, turning a tab that straddles the cut into spaces.</summary>
    private static string StripSpaces(string line, int columns)
    {
        var width = 0;
        var position = 0;

        while (position < line.Length && width < columns && line[position] is ' ' or '\t')
        {
            width += line[position] == '\t' ? 4 : 1;
            position++;
        }

        var remainder = line[position..];

        return width > columns ? new string(' ', width - columns) + remainder : remainder;
    }

    private static string Join(IReadOnlyList<string> lines, int start, int end)
    {
        var text = new StringBuilder();

        for (var position = start; position < end; position++)
        {
            if (position > start) text.Append('\n');

            text.Append(lines[position]);
        }

        return text.ToString();
    }
}
