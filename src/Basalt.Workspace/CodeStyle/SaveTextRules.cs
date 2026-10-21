using System.Text.RegularExpressions;

namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// The file-level rules a save applies: line endings, trailing whitespace, final newline.
/// </summary>
/// <remarks>
/// Visual Studio gets these from the editor, not from a formatter, and so does a repository's
/// .editorconfig: they hold for the whole file whether or not Format on Save is on.
/// </remarks>
public static partial class SaveTextRules
{
    /// <summary>
    /// The text as the style wants it saved.
    ///
    /// For a Visual Basic file the user's defaults apply too; any other file is touched only
    /// where an .editorconfig asked, since the defaults on the Code Style page are Visual Basic's.
    /// </summary>
    public static string Apply(string text, EffectiveCodeStyle style, string filePath)
    {
        var isVisualBasic = string.Equals(Path.GetExtension(filePath), ".vb", StringComparison.OrdinalIgnoreCase);

        bool Wanted(string key) => isVisualBasic || style.FromEditorConfig.Contains(key);

        var result = text;

        if (style.EndOfLine is { } endOfLine && Wanted("end_of_line"))
            result = LineBreak().Replace(result, endOfLine);

        if (style.TrimTrailingWhitespace && Wanted("trim_trailing_whitespace"))
            result = TrailingBlanks().Replace(result, "");

        if (style.InsertFinalNewline && Wanted("insert_final_newline") && result.Length > 0 && !EndsWithBreak(result))
            result += style.EndOfLine is { } && Wanted("end_of_line") ? style.EndOfLine : DominantBreak(result);

        return result;
    }

    private static bool EndsWithBreak(string text) => text[^1] is '\n' or '\r';

    /// <summary>The file's own line ending, so a final newline does not mix two styles into one file.</summary>
    private static string DominantBreak(string text)
    {
        var crlf = text.Split("\r\n").Length - 1;
        var lf = text.Count(c => c == '\n') - crlf;

        return crlf > lf ? "\r\n" : "\n";
    }

    [GeneratedRegex(@"\r\n|\r|\n")]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"[ \t]+(?=\r\n|\r|\n|$)")]
    private static partial Regex TrailingBlanks();
}
