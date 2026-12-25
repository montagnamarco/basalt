using System.Text.RegularExpressions;

namespace Basalt.Workspace.Ai.Markdown;

public enum MarkdownLinkKind
{
    /// <summary>An http or https address, opened in the browser.</summary>
    Web,

    /// <summary>A file of the solution, opened in the editor.</summary>
    File,

    /// <summary>Anything else: a reply cannot make the IDE run a command or follow an unknown scheme.</summary>
    Ignored
}

/// <param name="Target">The address for <see cref="MarkdownLinkKind.Web"/>, the path for <see cref="MarkdownLinkKind.File"/>.</param>
/// <param name="Line">The line a file link points at, one-based; zero when it names none.</param>
public sealed record MarkdownLinkTarget(MarkdownLinkKind Kind, string Target, int Line = 0)
{
    public static MarkdownLinkTarget Ignored { get; } = new(MarkdownLinkKind.Ignored, "");
}

/// <summary>What a link or a piece of inline code in a reply points at.</summary>
public static partial class MarkdownLinks
{
    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "vb", "cs", "fs", "vbproj", "csproj", "fsproj", "sln", "slnx", "props", "targets", "json", "xml", "md", "txt",
        "config", "resx", "vbhtml", "vbrazor", "vbpage", "razor", "cshtml", "html", "htm", "css", "scss", "js", "ts", "yml",
        "yaml", "sql", "axaml", "xaml", "editorconfig", "ini", "toml", "sh", "ps1", "cmd", "bat"
    };

    [GeneratedRegex(@"^(?<path>.+?)(?:[:#](?:L)?(?<line>\d{1,7})(?:[:,](?:C)?\d{1,5})?(?:-L?\d{1,7})?)$", RegexOptions.IgnoreCase)]
    private static partial Regex LineSuffix();

    [GeneratedRegex(@"^(?<path>[^\s()]+)\((?<line>\d{1,7})(?:,\d{1,5})?\)$")]
    private static partial Regex ParenthesisedLine();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DrivePath();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*:")]
    private static partial Regex Scheme();

    /// <summary>Decides what a link's address means; the reply is not trusted, so only two kinds are acted on.</summary>
    public static MarkdownLinkTarget Classify(string? url)
    {
        var address = url?.Trim() ?? "";

        if (address.Length == 0 || address[0] == '#') return MarkdownLinkTarget.Ignored;

        if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var isWeb = Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0;

            return isWeb ? new MarkdownLinkTarget(MarkdownLinkKind.Web, address) : MarkdownLinkTarget.Ignored;
        }

        if (address.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return ClassifyFileUri(address);

        if (DrivePath().IsMatch(address)) return ClassifyPath(address);

        // "Form1.vb:42" looks like a scheme and is a path; "javascript:alert(1)" is a scheme.
        if (Scheme().IsMatch(address) && !LineSuffix().IsMatch(address)) return MarkdownLinkTarget.Ignored;

        return ClassifyPath(address);
    }

    /// <summary>
    /// Whether a piece of inline code names a file, such as <c>Form1.vb:42</c> or <c>src/Program.vb</c>.
    ///
    /// A bare <c>Console.WriteLine</c> is code, not a file, so a name needs a
    /// known extension, a folder or a line number before it counts.
    /// </summary>
    public static bool TryParseFileReference(string? text, out string path, out int line)
    {
        path = "";
        line = 0;

        var candidate = text?.Trim() ?? "";

        if (candidate.Length is 0 or > 260 || candidate.Any(char.IsControl) || candidate.Contains(' ')) return false;

        var target = Classify(candidate);

        if (target.Kind != MarkdownLinkKind.File) return false;

        var name = Path.GetFileName(target.Target.TrimEnd('/', '\\'));
        var extension = Path.GetExtension(name).TrimStart('.');
        var hasFolder = target.Target.Contains('/') || target.Target.Contains('\\');
        var looksLikeFile = extension.Length is > 0 and <= 10 && extension.All(char.IsLetterOrDigit);

        if (!looksLikeFile || !(KnownExtensions.Contains(extension) || hasFolder || target.Line > 0)) return false;

        path = target.Target;
        line = target.Line;

        return true;
    }

    private static MarkdownLinkTarget ClassifyFileUri(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsFile) return MarkdownLinkTarget.Ignored;

        var line = LineOf(uri.Fragment.TrimStart('#'));

        return new MarkdownLinkTarget(MarkdownLinkKind.File, uri.LocalPath, line);
    }

    private static MarkdownLinkTarget ClassifyPath(string address)
    {
        var withoutQuery = address.Split('?')[0];
        var parenthesised = ParenthesisedLine().Match(withoutQuery);

        if (parenthesised.Success)
            return new MarkdownLinkTarget(MarkdownLinkKind.File, Decode(parenthesised.Groups["path"].Value), LineOf(parenthesised.Groups["line"].Value));

        var suffix = LineSuffix().Match(withoutQuery);

        if (suffix.Success)
            return new MarkdownLinkTarget(MarkdownLinkKind.File, Decode(suffix.Groups["path"].Value), LineOf(suffix.Groups["line"].Value));

        // A fragment that is not a line number names a heading, not a place in a file.
        var fragment = withoutQuery.IndexOf('#');
        var path = fragment >= 0 ? withoutQuery[..fragment] : withoutQuery;

        return path.Length == 0 ? MarkdownLinkTarget.Ignored : new MarkdownLinkTarget(MarkdownLinkKind.File, Decode(path));
    }

    private static int LineOf(string text) =>
        int.TryParse(text.TrimStart('L', 'l'), out var line) && line > 0 ? line : 0;

    private static string Decode(string path)
    {
        try
        {
            return Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            return path;
        }
    }
}
