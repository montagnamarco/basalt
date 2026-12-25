using Basalt.Extensibility;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>
/// A suggestion of the editor, with the server item it came from.
/// </summary>
/// <param name="Suggestion">What the editor draws and inserts at the caret.</param>
/// <param name="Item">The item to report back to the server.</param>
/// <param name="HeadUnits">
/// How much of the item's text, in normalised characters, was already in the
/// document before the caret: counted in the item's text, the server's
/// accepted length starts from its beginning, not from the caret.
/// </param>
internal sealed record CopilotOffer(InlineSuggestion Suggestion, CopilotCompletionItem Item, int HeadUnits);

/// <summary>
/// Turns what the server returned into what the editor can show: a pure
/// insertion at the caret.
///
/// The server's item replaces a range. Copilot usually starts the range where
/// the current word starts, so the item's text repeats what was typed, and may
/// end the range after the caret to take over a closing bracket the editor
/// already inserted. The editor shows text at the caret and never deletes, so
/// an item is accepted only when the document after replacing the range equals
/// the document with something merely inserted at the caret; otherwise the
/// item is dropped rather than shown as something it is not.
/// </summary>
internal static class CopilotSuggestionMapper
{
    /// <summary>The offer for an item, or null when it cannot be shown as an insertion at the caret.</summary>
    public static CopilotOffer? ToOffer(string text, int caret, CopilotCompletionItem item)
    {
        var range = item.Range ?? new LspRange(LspPositions.ToPosition(text, caret), LspPositions.ToPosition(text, caret));

        var caretLine = LspPositions.ToPosition(text, caret).Line;

        // A range that starts on another line is an edit elsewhere, not a continuation of this line.
        if (range.Start.Line != caretLine) return null;

        var start = LspPositions.ToOffset(text, range.Start);
        var end = LspPositions.ToOffset(text, range.End);

        // The range must surround the caret: text replaced entirely before or after it is an edit, not an insertion.
        if (start > caret || end < caret) return null;

        var inserted = Normalize(item.InsertText);
        var typedBeforeCaret = Normalize(text[start..caret]);
        var existingAfterCaret = Normalize(text[caret..end]);

        if (!inserted.StartsWith(typedBeforeCaret, StringComparison.Ordinal)) return null;

        var addition = inserted[typedBeforeCaret.Length..];

        if (existingAfterCaret.Length > 0)
        {
            if (!addition.EndsWith(existingAfterCaret, StringComparison.Ordinal)) return null;

            addition = addition[..^existingAfterCaret.Length];
        }

        if (addition.Length == 0) return null;

        return new CopilotOffer(new InlineSuggestion(addition, caret), item, typedBeforeCaret.Length);
    }

    /// <summary>
    /// How many characters of the server's own text correspond to the given
    /// number of normalised characters of it: a <c>\r\n</c> counts as one
    /// character in the editor and as two in the item.
    /// </summary>
    public static int OriginalLength(string original, int normalisedUnits)
    {
        var units = 0;
        var index = 0;

        while (index < original.Length && units < normalisedUnits)
        {
            index += original[index] == '\r' && index + 1 < original.Length && original[index + 1] == '\n' ? 2 : 1;
            units++;
        }

        return index;
    }

    /// <summary>The editor holds one newline in memory and writes the document's own when it inserts.</summary>
    internal static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
