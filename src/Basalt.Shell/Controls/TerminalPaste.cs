namespace Basalt.Shell.Controls;

/// <summary>Prepares clipboard text for a program that reads it as typed input.</summary>
internal static class TerminalPaste
{
    private const string BracketedPasteStart = "\u001b[200~";
    private const string BracketedPasteEnd = "\u001b[201~";

    /// <summary>
    /// The text to write for a paste. A line break is what the Enter key sends, a carriage return. The paste
    /// markers are removed from the text itself: left in, a clipboard could end the bracket early and have the rest
    /// run as if typed.
    /// </summary>
    public static string Prepare(string text, bool bracketed)
    {
        var clean = text;

        // Removing one marker can join the pieces on either side of it into another, so it repeats until none is left.
        while (true)
        {
            var stripped = clean.Replace(BracketedPasteEnd, "").Replace(BracketedPasteStart, "");
            if (stripped == clean) break;

            clean = stripped;
        }

        clean = clean.ReplaceLineEndings("\r");

        return bracketed ? BracketedPasteStart + clean + BracketedPasteEnd : clean;
    }
}
