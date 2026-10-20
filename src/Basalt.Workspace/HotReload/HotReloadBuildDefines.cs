using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// The conditional compilation constants the build passed to the Visual Basic compiler, put back into the
/// workspace's compilation so the deltas are computed against the program that was really built.
/// </summary>
/// <remarks>
/// On macOS and Linux MSBuildWorkspace loses the string-valued constants: the design-time command line arrives
/// with its backslashes turned into slashes (<c>/define:CONFIG=/"Debug/"</c>), and the constants it cannot parse
/// are dropped, so <c>_MyType</c>, <c>CONFIG</c> and <c>DEBUG</c> are missing. The compilation then lacks the My
/// types and compiles <c>#If DEBUG</c> differently from the build, and no delta made from it would match the
/// running program. The list to put back is the one in the built PDB (<see cref="HotReloadBuildOptions"/>).
/// </remarks>
public static class HotReloadBuildDefines
{
    /// <summary>
    /// The constants the compiler adds to every compilation itself. They are not part of the project's list, and
    /// VBC_VER is written in the machine's culture ("17,13"), which the comma-separated list cannot hold.
    /// </summary>
    private static readonly string[] CompilerOwned = ["VBC_VER", "TARGET"];

    /// <summary>
    /// Parses a <c>FinalDefineConstants</c> value with the compiler's own reader of <c>/define:</c>. Null when the
    /// compiler reports it malformed.
    /// </summary>
    public static IReadOnlyDictionary<string, object>? Parse(string defineConstants)
    {
        var symbols = VisualBasicCommandLineParser.ParseConditionalCompilationSymbols(
            defineConstants,
            out var diagnostics);

        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)) return null;

        return symbols.ToDictionary(symbol => symbol.Key, symbol => symbol.Value);
    }

    /// <summary>
    /// Parses the "define" value of the PDB's options record, leaving out VBC_VER and TARGET. Null when the value
    /// is not a list the compiler can read.
    /// </summary>
    /// <remarks>
    /// The compiler writes the values in the machine's culture, so a decimal comma splits one constant into two
    /// pieces: VBC_VER=17,13 and a user's APP_LEVEL=1.5 recorded as APP_LEVEL=1,5. A piece that does not start like
    /// a constant's name belongs to the one before it, as does anything inside an open quotation mark.
    /// </remarks>
    public static IReadOnlyDictionary<string, object>? ParseFromPdb(string defineValue)
    {
        var entries = SplitEntries(defineValue);

        if (entries is null) return null;

        var kept = entries
            .Where(entry => !CompilerOwned.Contains(entry.Split('=')[0].Trim(), StringComparer.OrdinalIgnoreCase))
            .Select(WithDecimalPoint);

        return Parse(string.Join(",", kept));
    }

    private static List<string>? SplitEntries(string defineValue)
    {
        var entries = new List<string>();

        foreach (var piece in defineValue.Split(','))
        {
            var insideQuotes = entries.Count > 0 && entries[^1].Count(character => character == '"') % 2 == 1;

            if (insideQuotes || (entries.Count > 0 && piece.Length > 0 && !StartsLikeAName(piece)))
            {
                entries[^1] += "," + piece;
                continue;
            }

            if (piece.Length == 0) continue;

            // Nothing before it to belong to: the list does not begin with a constant.
            if (!StartsLikeAName(piece)) return null;

            entries.Add(piece);
        }

        return entries;
    }

    private static bool StartsLikeAName(string piece) => char.IsLetter(piece[0]) || piece[0] == '_';

    /// <summary>"APP_LEVEL=1,5" as the compiler reads a number: "APP_LEVEL=1.5".</summary>
    private static string WithDecimalPoint(string entry)
    {
        var separator = entry.IndexOf('=');

        if (separator < 0) return entry;

        var value = entry[(separator + 1)..];
        var isCommaNumber = System.Text.RegularExpressions.Regex.IsMatch(value, @"^-?\d+,\d+$");

        return isCommaNumber ? entry[..(separator + 1)] + value.Replace(',', '.') : entry;
    }

    /// <summary>The constants without the ones the compiler adds itself.</summary>
    internal static IReadOnlyDictionary<string, object> WithoutCompilerOwned(IReadOnlyDictionary<string, object> defines) =>
        defines
            .Where(pair => !CompilerOwned.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

    /// <summary>
    /// The project with every document parsed under <paramref name="defines"/> added to the constants it has.
    /// Those it already has are kept: the compiler's own VBC_VER and TARGET are only in the workspace's list.
    /// </summary>
    public static Project Apply(Project project, IReadOnlyDictionary<string, object> defines)
    {
        if (project.ParseOptions is not VisualBasicParseOptions parseOptions) return project;

        // Visual Basic constants are case-insensitive, so _MyType and _MYTYPE are the one constant.
        var merged = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var symbol in parseOptions.PreprocessorSymbols) merged[symbol.Key] = symbol.Value;

        foreach (var (name, value) in defines) merged[name] = value;

        var repaired = parseOptions.WithPreprocessorSymbols(merged);
        var reparsed = project.WithParseOptions(repaired);

        // The compiler parses its My template with the compilation options' own parse options, and _MyType there
        // decides which My members exist, so those options are given the constants too.
        if (reparsed.CompilationOptions is not VisualBasicCompilationOptions compilationOptions) return reparsed;

        return reparsed.WithCompilationOptions(compilationOptions.WithParseOptions(repaired));
    }
}
