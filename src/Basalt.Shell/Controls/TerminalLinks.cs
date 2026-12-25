using System.Text;
using System.Text.RegularExpressions;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>Finds the web address under a cell: one the program marked as a link, or one that merely looks like one.</summary>
internal static partial class TerminalLinks
{
    /// <summary>Characters that end an address when they come last: they belong to the sentence around it.</summary>
    private const string TrailingPunctuation = ".,;:!?'\"]}>";

    [GeneratedRegex(@"https?://[^\s<>""`\\^{|}\u0000-\u001f]+", RegexOptions.IgnoreCase)]
    private static partial Regex AddressPattern();

    /// <summary>The http or https address at a cell, or null. Other schemes are never returned: a program must not be
    /// able to make a click launch something else.</summary>
    public static string? AddressAt(TerminalSnapshot snapshot, int row, int column)
    {
        var marked = snapshot.LinkOf(snapshot[row, column]);
        if (marked is not null) return IsWebAddress(marked) ? marked : null;

        return DetectAddress(snapshot, row, column);
    }

    private static string? DetectAddress(TerminalSnapshot snapshot, int row, int column)
    {
        var first = row;
        while (first > 0 && snapshot.RowWraps(first - 1)) first--;

        var last = row;
        while (last < snapshot.Rows - 1 && snapshot.RowWraps(last)) last++;

        // Each character of the text is mapped back to the cell it came from, to find which one was clicked.
        var text = new StringBuilder();
        var cells = new List<int>();

        for (var line = first; line <= last; line++)
        {
            for (var cellColumn = 0; cellColumn < snapshot.Columns; cellColumn++)
            {
                var cellText = snapshot[line, cellColumn].Text;
                text.Append(cellText);

                for (var character = 0; character < cellText.Length; character++) cells.Add(line * snapshot.Columns + cellColumn);
            }
        }

        var clicked = row * snapshot.Columns + column;
        if (snapshot[row, column].Span == TerminalCellSpan.WideTail) clicked--;

        foreach (Match match in AddressPattern().Matches(text.ToString()))
        {
            var end = match.Index + match.Length - 1;
            if (cells[match.Index] > clicked || cells[end] < clicked) continue;

            var address = Trimmed(match.Value);

            return IsWebAddress(address) ? address : null;
        }

        return null;
    }

    /// <summary>Drops the punctuation that ends a sentence, and a closing bracket that has no opening one in the address.</summary>
    private static string Trimmed(string address)
    {
        while (address.Length > 0)
        {
            var last = address[^1];
            var unbalancedBracket = last == ')' && address.Count(character => character == ')') > address.Count(character => character == '(');

            if (!TrailingPunctuation.Contains(last) && !unbalancedBracket) break;

            address = address[..^1];
        }

        return address;
    }

    private static bool IsWebAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
