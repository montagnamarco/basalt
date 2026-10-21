using System.Globalization;
using Basalt.Core.Settings;
using Microsoft.CodeAnalysis;

namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// The code style that applies to one file: the user's defaults from Settings,
/// then whatever the .editorconfig files above the file set on top of them.
/// </summary>
/// <param name="Options">Every option, by .editorconfig key, lower case as Roslyn reads them.</param>
/// <param name="FromEditorConfig">The keys an .editorconfig set, so the page can say so.</param>
/// <param name="Files">The .editorconfig files that were read, nearest first.</param>
public sealed record EffectiveCodeStyle(
    IReadOnlyDictionary<string, string> Options,
    IReadOnlySet<string> FromEditorConfig,
    IReadOnlyList<string> Files)
{
    public string? Get(string key) => Options.TryGetValue(key, out var value) ? value : null;

    /// <summary>The width of one indentation level.</summary>
    public int IndentSize
    {
        get
        {
            // "tab" is a legal value: indent as wide as a tab is.
            var text = Get("indent_size");
            var tabWidth = int.TryParse(Get("tab_width"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
                ? width
                : 4;

            if (string.Equals(text, "tab", StringComparison.OrdinalIgnoreCase)) return Math.Clamp(tabWidth, 1, 32);

            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
                ? Math.Clamp(size, 1, 32)
                : 4;
        }
    }

    public int TabSize =>
        int.TryParse(Get("tab_width"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            ? Math.Clamp(width, 1, 32)
            : IndentSize;

    public bool UseTabs => string.Equals(Get("indent_style"), "tab", StringComparison.OrdinalIgnoreCase);

    /// <summary>"\n", "\r\n" or "\r" when saving converts line endings; null leaves a file's own.</summary>
    public string? EndOfLine => Get("end_of_line")?.ToLowerInvariant() switch
    {
        "lf" => "\n",
        "crlf" => "\r\n",
        "cr" => "\r",
        _ => null
    };

    public bool TrimTrailingWhitespace => string.Equals(Get("trim_trailing_whitespace"), "true", StringComparison.OrdinalIgnoreCase);

    public bool InsertFinalNewline => string.Equals(Get("insert_final_newline"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the style of a file. Reads .editorconfig files, so call it from a
    /// background thread; without a path only the user's defaults apply.
    /// </summary>
    public static EffectiveCodeStyle Resolve(string? filePath, IdeSettings settings)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var pair in CodeStyleCatalog.ForExport(settings)) options[pair.Key] = pair.Value.ToLowerInvariant();

        if (filePath is not { Length: > 0 }) return new EffectiveCodeStyle(options, new HashSet<string>(), []);

        var files = new List<string>();
        var configs = new List<AnalyzerConfig>();

        for (var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
             directory is not null;
             directory = Path.GetDirectoryName(directory))
        {
            var candidate = Path.Combine(directory, ".editorconfig");

            if (!TryRead(candidate, out var text)) continue;

            var config = AnalyzerConfig.Parse(text, candidate);

            files.Add(candidate);
            configs.Add(config);

            // "root = true" in the preamble ends the search: files above it are not this project's.
            if (EditorConfigText.ValueIn(text, "", "root") is { } root
                && string.Equals(root, "true", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        if (configs.Count == 0) return new EffectiveCodeStyle(options, new HashSet<string>(), files);

        var set = AnalyzerConfigSet.Create(configs);
        var fromFiles = set.GetOptionsForSourcePath(Path.GetFullPath(filePath)).AnalyzerOptions;

        foreach (var pair in fromFiles) options[pair.Key] = pair.Value;

        return new EffectiveCodeStyle(options, new HashSet<string>(fromFiles.Keys, StringComparer.Ordinal), files);
    }

    private static bool TryRead(string path, out string text)
    {
        text = "";

        try
        {
            if (!File.Exists(path)) return false;

            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable file is as good as absent: formatting must not stop for it.
            return false;
        }
    }
}
