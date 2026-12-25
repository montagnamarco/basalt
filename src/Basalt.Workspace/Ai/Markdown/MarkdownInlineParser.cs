using System.Text;

namespace Basalt.Workspace.Ai.Markdown;

/// <summary>
/// Reads the inline part of Markdown: emphasis, code spans, links and bare URLs.
///
/// A stack of open delimiters and open brackets is kept while the text is read
/// once, from left to right. An opener that never finds its closer is turned
/// back into the characters it was, which is also what a reply that has not
/// finished arriving looks like. The search for an opener looks back a bounded
/// number of entries, so a line of nothing but asterisks costs no more than a
/// line of words.
/// </summary>
internal sealed class MarkdownInlineParser
{
    private const int MaxOpenEntries = 256;
    private const int MaxLookback = 48;

    /// <summary>
    /// The longest run of * _ or ~ read as emphasis. Every pair of a run nests one level deeper, and whoever draws
    /// the result walks it recursively: a line of thousands of asterisks would end the program with a stack overflow.
    /// </summary>
    private const int MaxDelimiterRun = 12;

    private const int MaxDestinationLength = 2048;

    private enum EntryKind { Root, Delimiter, Bracket }

    /// <summary>An open delimiter run or bracket, and what was read since it opened.</summary>
    private sealed class Entry(EntryKind kind, char character, int count, int originalCount, bool canOpen, bool canClose, bool isImage = false)
    {
        public EntryKind Kind { get; } = kind;
        public char Character { get; } = character;
        public int Count { get; set; } = count;
        public int OriginalCount { get; } = originalCount;
        public bool CanOpen { get; } = canOpen;
        public bool CanClose { get; } = canClose;
        public bool IsImage { get; } = isImage;
        public List<MarkdownInlineNode> Children { get; set; } = [];
    }

    private readonly string _text;
    private readonly List<Entry> _open = [new Entry(EntryKind.Root, ' ', 0, 0, false, false)];
    private readonly StringBuilder _pending = new();
    private Dictionary<int, List<int>>? _backtickRuns;
    private readonly Dictionary<int, int> _backtickCursor = [];
    private int _bracketCount;

    private MarkdownInlineParser(string text) => _text = text;

    public static IReadOnlyList<MarkdownInlineNode> Parse(string text)
    {
        if (text.Length == 0) return [];

        return new MarkdownInlineParser(text).ReadAll();
    }

    private IReadOnlyList<MarkdownInlineNode> ReadAll()
    {
        var position = 0;

        while (position < _text.Length) position = ReadAt(position);

        FlushText();

        while (_open.Count > 1) CloseAsText();

        return MergeText(_open[0].Children);
    }

    private int ReadAt(int position)
    {
        var character = _text[position];

        switch (character)
        {
            case '\\': return ReadEscape(position);
            case '`': return ReadCodeSpan(position);
            case '*':
            case '_':
                return ReadDelimiterRun(position, character);
            case '~': return ReadStrikeRun(position);
            case '[': return OpenBracket(position, isImage: false, width: 1);
            case '!' when position + 1 < _text.Length && _text[position + 1] == '[':
                return OpenBracket(position, isImage: true, width: 2);
            case ']': return CloseBracket(position);
            case '<': return ReadAngleLink(position);
            case '&': return ReadEntity(position);
            case '\n': return ReadLineBreak(position);
            case 'h':
            case 'H':
                return ReadBareUrl(position);
            default:
                _pending.Append(character);
                return position + 1;
        }
    }

    // Escapes, line breaks, entities

    private int ReadEscape(int position)
    {
        if (position + 1 >= _text.Length)
        {
            _pending.Append('\\');
            return position + 1;
        }

        var next = _text[position + 1];

        if (next == '\n')
        {
            AddNode(new MarkdownLineBreak(true));
            return SkipSpaces(position + 2);
        }

        if (char.IsAscii(next) && (char.IsPunctuation(next) || char.IsSymbol(next)))
        {
            _pending.Append(next);
            return position + 2;
        }

        _pending.Append('\\');

        return position + 1;
    }

    private int ReadLineBreak(int position)
    {
        var isHard = _pending.Length >= 2 && _pending[^1] == ' ' && _pending[^2] == ' ';

        while (_pending.Length > 0 && _pending[^1] == ' ') _pending.Length--;

        AddNode(new MarkdownLineBreak(isHard));

        return SkipSpaces(position + 1);
    }

    private int SkipSpaces(int position)
    {
        while (position < _text.Length && _text[position] == ' ') position++;

        return position;
    }

    private static readonly Dictionary<string, char> NamedEntities = new()
    {
        ["amp"] = '&', ["lt"] = '<', ["gt"] = '>', ["quot"] = '"', ["apos"] = '\'', ["nbsp"] = '\u00A0'
    };

    private int ReadEntity(int position)
    {
        var end = _text.IndexOf(';', position + 1, Math.Min(10, _text.Length - position - 1));

        if (end > position + 1 && TryDecodeEntity(_text.AsSpan(position + 1, end - position - 1), out var decoded))
        {
            _pending.Append(decoded);
            return end + 1;
        }

        _pending.Append('&');

        return position + 1;
    }

    private static bool TryDecodeEntity(ReadOnlySpan<char> name, out char decoded)
    {
        decoded = default;

        if (name[0] != '#') return NamedEntities.TryGetValue(name.ToString(), out decoded);

        var isHex = name.Length > 1 && name[1] is 'x' or 'X';
        var digits = name[(isHex ? 2 : 1)..];

        if (digits.IsEmpty || !int.TryParse(digits, isHex ? System.Globalization.NumberStyles.HexNumber : System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var code))
            return false;

        if (code is < 32 or > 0xFFFF || char.IsSurrogate((char)code)) return false;

        decoded = (char)code;

        return true;
    }

    // Code spans

    private int ReadCodeSpan(int position)
    {
        var length = RunLength(position, '`');
        var close = FindClosingBackticks(position + length, length);

        if (close < 0)
        {
            _pending.Append('`', length);
            return position + length;
        }

        var code = _text[(position + length)..close].Replace('\n', ' ');

        // One space on each side is how a span can start or end with a backtick.
        if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0) code = code[1..^1];

        AddNode(new MarkdownCode(code));

        return close + length;
    }

    /// <summary>
    /// The start of the next run of exactly <paramref name="length"/> backticks, or -1.
    ///
    /// Every run is indexed once, and the cursor of each length only moves
    /// forward: looking for the closer of every opener in turn would be
    /// quadratic for a line of unmatched backticks.
    /// </summary>
    private int FindClosingBackticks(int from, int length)
    {
        _backtickRuns ??= IndexBacktickRuns();

        if (!_backtickRuns.TryGetValue(length, out var starts)) return -1;

        _backtickCursor.TryGetValue(length, out var cursor);

        while (cursor < starts.Count && starts[cursor] < from) cursor++;

        _backtickCursor[length] = cursor;

        return cursor < starts.Count ? starts[cursor] : -1;
    }

    private Dictionary<int, List<int>> IndexBacktickRuns()
    {
        var runs = new Dictionary<int, List<int>>();
        var position = 0;

        while (position < _text.Length)
        {
            if (_text[position] != '`')
            {
                position++;
                continue;
            }

            var length = RunLength(position, '`');

            if (!runs.TryGetValue(length, out var starts)) runs[length] = starts = [];

            starts.Add(position);
            position += length;
        }

        return runs;
    }

    // Emphasis and strike

    private int ReadDelimiterRun(int position, char character)
    {
        var length = RunLength(position, character);
        var (canOpen, canClose) = Flanking(position, length, character);

        HandleRun(character, length, canOpen, canClose);

        return position + length;
    }

    private int ReadStrikeRun(int position)
    {
        var length = RunLength(position, '~');

        if (length != 2)
        {
            _pending.Append('~', length);
            return position + length;
        }

        var (canOpen, canClose) = Flanking(position, length, '~');

        HandleRun('~', length, canOpen, canClose);

        return position + length;
    }

    private (bool CanOpen, bool CanClose) Flanking(int position, int length, char character)
    {
        var before = position == 0 ? ' ' : _text[position - 1];
        var after = position + length >= _text.Length ? ' ' : _text[position + length];

        var beforeSpace = char.IsWhiteSpace(before);
        var afterSpace = char.IsWhiteSpace(after);
        var beforePunctuation = char.IsPunctuation(before) || char.IsSymbol(before);
        var afterPunctuation = char.IsPunctuation(after) || char.IsSymbol(after);

        var leftFlanking = !afterSpace && (!afterPunctuation || beforeSpace || beforePunctuation);
        var rightFlanking = !beforeSpace && (!beforePunctuation || afterSpace || afterPunctuation);

        if (character != '_') return (leftFlanking, rightFlanking);

        // An underscore inside a word is not emphasis: snake_case_names stay as written.
        return (leftFlanking && (!rightFlanking || beforePunctuation), rightFlanking && (!leftFlanking || afterPunctuation));
    }

    private void HandleRun(char character, int length, bool canOpen, bool canClose)
    {
        if (length > MaxDelimiterRun)
        {
            _pending.Append(character, length);
            return;
        }

        FlushText();

        var remaining = length;

        while (canClose && remaining > 0)
        {
            var openerIndex = FindOpener(character, length, canOpen);

            if (openerIndex < 0) break;

            remaining -= Match(openerIndex, character, remaining);
        }

        if (remaining == 0) return;

        if (canOpen && _open.Count < MaxOpenEntries)
            _open.Add(new Entry(EntryKind.Delimiter, character, remaining, length, canOpen, canClose));
        else
            _pending.Append(character, remaining);
    }

    private int FindOpener(char character, int closerLength, bool closerCanOpen)
    {
        var floor = Math.Max(1, _open.Count - MaxLookback);

        for (var index = _open.Count - 1; index >= floor; index--)
        {
            var entry = _open[index];

            if (entry.Kind == EntryKind.Bracket) return -1;

            if (entry.Character != character || !entry.CanOpen) continue;

            // Both lengths a multiple of 3 together are allowed; otherwise a pair
            // that could be either an opener or a closer must not sum to one.
            var sum = entry.OriginalCount + closerLength;
            var blocked = (closerCanOpen || entry.CanClose)
                && sum % 3 == 0
                && !(entry.OriginalCount % 3 == 0 && closerLength % 3 == 0);

            if (character == '~') blocked = false;

            if (!blocked) return index;
        }

        return -1;
    }

    /// <summary>Wraps what was read since the opener; returns how many characters of the closer were used.</summary>
    private int Match(int openerIndex, char character, int closerRemaining)
    {
        while (_open.Count - 1 > openerIndex) CloseAsText();

        var opener = _open[openerIndex];
        var used = character == '~' ? 2 : Math.Min(Math.Min(opener.Count, closerRemaining), 2);

        var kind = character == '~'
            ? MarkdownEmphasisKind.Strike
            : used == 2 ? MarkdownEmphasisKind.Bold : MarkdownEmphasisKind.Italic;

        var node = new MarkdownEmphasis(kind, MergeText(opener.Children));

        opener.Count -= used;

        if (opener.Count > 0)
        {
            opener.Children = [node];
            return used;
        }

        _open.RemoveAt(openerIndex);
        _open[^1].Children.Add(node);

        return used;
    }

    // Links and images

    private int OpenBracket(int position, bool isImage, int width)
    {
        if (_open.Count >= MaxOpenEntries)
        {
            _pending.Append(_text, position, width);
            return position + width;
        }

        FlushText();
        _open.Add(new Entry(EntryKind.Bracket, '[', 1, 1, false, false, isImage));
        _bracketCount++;

        return position + width;
    }

    private int CloseBracket(int position)
    {
        FlushText();

        var bracketIndex = _open.FindLastIndex(entry => entry.Kind == EntryKind.Bracket);

        if (bracketIndex < 0)
        {
            _pending.Append(']');
            return position + 1;
        }

        if (position + 1 < _text.Length && _text[position + 1] == '(' && TryReadDestination(position + 2, out var url, out var end))
        {
            while (_open.Count - 1 > bracketIndex) CloseAsText();

            var bracket = _open[bracketIndex];
            var children = StripLinks(MergeText(bracket.Children));

            _open.RemoveAt(bracketIndex);
            _bracketCount--;
            _open[^1].Children.Add(new MarkdownLink(url, children, bracket.IsImage));

            return end;
        }

        // Not a link: the brackets are the characters they were.
        while (_open.Count - 1 > bracketIndex) CloseAsText();

        CloseAsText();
        _pending.Append(']');

        return position + 1;
    }

    /// <summary>Reads <c>url "title")</c> after the opening parenthesis; the title is dropped.</summary>
    private bool TryReadDestination(int start, out string url, out int end)
    {
        url = "";
        end = start;

        var position = SkipSpaces(start);
        var limit = Math.Min(_text.Length, position + MaxDestinationLength);

        if (position < _text.Length && _text[position] == '<')
        {
            var searchFrom = position + 1;
            var close = searchFrom < limit ? _text.IndexOf('>', searchFrom, limit - searchFrom) : -1;

            if (close < 0) return false;

            url = _text[(position + 1)..close];
            position = close + 1;
        }
        else
        {
            var begin = position;
            var depth = 0;

            while (position < limit && _text[position] is not (' ' or '\n'))
            {
                var character = _text[position];

                if (character == '(')
                {
                    depth++;
                }
                else if (character == ')')
                {
                    if (depth == 0) break;

                    depth--;
                }

                position++;
            }

            if (depth > 0) return false;

            url = _text[begin..position];
        }

        position = SkipSpaces(position);

        if (position < _text.Length && _text[position] is '"' or '\'')
        {
            var quote = _text[position];
            var closeQuote = _text.IndexOf(quote, position + 1);

            if (closeQuote < 0 || closeQuote >= limit) return false;

            position = SkipSpaces(closeQuote + 1);
        }

        if (position >= _text.Length || _text[position] != ')') return false;

        end = position + 1;

        return true;
    }

    private static List<MarkdownInlineNode> StripLinks(IReadOnlyList<MarkdownInlineNode> nodes)
    {
        var result = new List<MarkdownInlineNode>(nodes.Count);

        foreach (var node in nodes)
        {
            switch (node)
            {
                case MarkdownLink link:
                    result.AddRange(link.Children);
                    break;
                case MarkdownEmphasis emphasis:
                    result.Add(emphasis with { Children = StripLinks(emphasis.Children) });
                    break;
                default:
                    result.Add(node);
                    break;
            }
        }

        return result;
    }

    // Autolinks

    private int ReadAngleLink(int position)
    {
        var close = _text.IndexOf('>', position + 1, Math.Min(MaxDestinationLength, _text.Length - position - 1));

        if (close > position + 1)
        {
            var target = _text[(position + 1)..close];

            if (IsAutolink(target))
            {
                AddNode(new MarkdownLink(target, [new MarkdownText(target)]));
                return close + 1;
            }
        }

        _pending.Append('<');

        return position + 1;
    }

    private static bool IsAutolink(string target) =>
        !target.Any(char.IsWhiteSpace)
        && (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));

    private int ReadBareUrl(int position)
    {
        var previous = position == 0 ? ' ' : _text[position - 1];

        if (_bracketCount == 0 && !char.IsLetterOrDigit(previous) && HasUrlScheme(position))
        {
            var end = position;

            while (end < _text.Length && !char.IsWhiteSpace(_text[end]) && _text[end] != '<') end++;

            end = TrimUrlEnd(position, end);

            if (end - position > 8)
            {
                var url = _text[position..end];

                AddNode(new MarkdownLink(url, [new MarkdownText(url)]));

                return end;
            }
        }

        _pending.Append(_text[position]);

        return position + 1;
    }

    private bool HasUrlScheme(int position) =>
        string.Compare(_text, position, "http://", 0, 7, StringComparison.OrdinalIgnoreCase) == 0
        || string.Compare(_text, position, "https://", 0, 8, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>Drops the punctuation that ends a sentence, and a closing bracket nothing opened.</summary>
    private int TrimUrlEnd(int start, int end)
    {
        // Counted once: an address of nothing but brackets would otherwise be counted again for each one dropped.
        var unopenedRound = CountIn(start, end, ')') - CountIn(start, end, '(');
        var unopenedSquare = CountIn(start, end, ']') - CountIn(start, end, '[');

        while (end > start)
        {
            var last = _text[end - 1];

            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '*' or '_')
            {
                end--;
                continue;
            }

            if (last == ')' && unopenedRound > 0)
            {
                unopenedRound--;
                end--;
                continue;
            }

            if (last == ']' && unopenedSquare > 0)
            {
                unopenedSquare--;
                end--;
                continue;
            }

            break;
        }

        return end;
    }

    private int CountIn(int start, int end, char character)
    {
        var count = 0;

        for (var position = start; position < end; position++)
            if (_text[position] == character) count++;

        return count;
    }

    // Building the result

    private int RunLength(int position, char character)
    {
        var end = position;

        while (end < _text.Length && _text[end] == character) end++;

        return end - position;
    }

    private void FlushText()
    {
        if (_pending.Length == 0) return;

        _open[^1].Children.Add(new MarkdownText(_pending.ToString()));
        _pending.Clear();
    }

    private void AddNode(MarkdownInlineNode node)
    {
        FlushText();
        _open[^1].Children.Add(node);
    }

    /// <summary>Gives up on the innermost opener: its characters stay, with what was read after it.</summary>
    private void CloseAsText()
    {
        FlushText();

        var entry = _open[^1];

        _open.RemoveAt(_open.Count - 1);

        if (entry.Kind == EntryKind.Bracket) _bracketCount--;

        var characters = entry.Kind == EntryKind.Bracket
            ? entry.IsImage ? "![" : "["
            : new string(entry.Character, entry.Count);

        var parent = _open[^1].Children;

        parent.Add(new MarkdownText(characters));
        parent.AddRange(entry.Children);
    }

    /// <summary>Joins neighbouring text nodes, which the delimiters that were given up on leave apart.</summary>
    private static List<MarkdownInlineNode> MergeText(IReadOnlyList<MarkdownInlineNode> nodes)
    {
        var merged = new List<MarkdownInlineNode>(nodes.Count);
        var run = new StringBuilder();

        void FlushRun()
        {
            if (run.Length == 0) return;

            merged.Add(new MarkdownText(run.ToString()));
            run.Clear();
        }

        foreach (var node in nodes)
        {
            if (node is MarkdownText text)
            {
                run.Append(text.Text);
                continue;
            }

            FlushRun();
            merged.Add(node);
        }

        FlushRun();

        return merged;
    }
}
