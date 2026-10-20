using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// The compiler options the build recorded in the program's portable PDB: the exact conditional compilation
/// constants and the language options it was compiled with.
/// </summary>
/// <remarks>
/// The compiler stores them as module custom debug information, a run of UTF-8 key and value strings each ended
/// by a null. They are the one list that is right for every project: the evaluated MSBuild property lacks the
/// constants a target adds later (NET, NET10_0, the *_OR_GREATER family), and MSBuildWorkspace on macOS and
/// Linux loses the string-valued ones.
/// </remarks>
public sealed class HotReloadBuildOptions
{
    private static readonly Guid CompilationOptionsKind = new("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8");

    private readonly IReadOnlyDictionary<string, string> _values;

    private HotReloadBuildOptions(IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, object> defines)
    {
        _values = values;
        Defines = defines;
    }

    /// <summary>The build's constants, without the two the compiler adds itself (see <see cref="HotReloadBuildDefines"/>).</summary>
    public IReadOnlyDictionary<string, object> Defines { get; }

    /// <summary>The options of the program's PDB, or null when it has none or they cannot be read.</summary>
    public static HotReloadBuildOptions? ReadFrom(MetadataReader pdbReader)
    {
        foreach (var handle in pdbReader.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
        {
            var information = pdbReader.GetCustomDebugInformation(handle);

            if (pdbReader.GetGuid(information.Kind) != CompilationOptionsKind) continue;

            return Parse(pdbReader.GetBlobBytes(information.Value));
        }

        return null;
    }

    /// <summary>Reads the blob of the options record. Null when the constants in it are malformed.</summary>
    public static HotReloadBuildOptions? Parse(byte[] blob)
    {
        var strings = Encoding.UTF8.GetString(blob).Split('\0');
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index + 1 < strings.Length; index += 2) values[strings[index]] = strings[index + 1];

        var defines = HotReloadBuildDefines.ParseFromPdb(values.GetValueOrDefault("define", ""));

        return defines is null ? null : new HotReloadBuildOptions(values, defines);
    }

    /// <summary>
    /// What differs between the compilation and the build, as the name of the option and its two values; null when
    /// they agree.
    /// A compilation that differs is not the program that runs, so no delta made from it would fit.
    /// </summary>
    public string? DescribeMismatch(Compilation compilation)
    {
        if (compilation.Options is not VisualBasicCompilationOptions options) return "language";

        // The options of the compilation, not those of its trees: the compiler recorded the former, and a tree
        // parsed with the language's defaults carries constants (_MYTYPE) that the record does not. Options that
        // were never given parse options recorded no constants.
        var symbols = options.ParseOptions?.PreprocessorSymbols ?? [];

        var compiledDefines = HotReloadBuildDefines.WithoutCompilerOwned(
            symbols.ToDictionary(symbol => symbol.Key, symbol => symbol.Value));

        if (!SameDefines(Defines, compiledDefines)) return "constants";

        var languageOptions = new (string Key, string Compiled)[]
        {
            ("option-strict", options.OptionStrict.ToString()),
            ("option-infer", options.OptionInfer.ToString()),
            ("option-explicit", options.OptionExplicit.ToString()),
            ("option-compare-text", options.OptionCompareText.ToString()),
            ("root-namespace", options.RootNamespace ?? ""),
        };

        foreach (var (key, compiled) in languageOptions)
        {
            // An option the build did not record is one it left empty, as the root namespace usually is.
            var built = _values.GetValueOrDefault(key, "");

            if (!string.Equals(built, compiled, StringComparison.OrdinalIgnoreCase))
                return $"{key}: {compiled} / {built}";
        }

        return null;
    }

    private static bool SameDefines(IReadOnlyDictionary<string, object> built, IReadOnlyDictionary<string, object> compiled)
    {
        if (built.Count != compiled.Count) return false;

        foreach (var (name, value) in built)
        {
            var match = compiled.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));

            if (match.Key is null) return false;

            if (Convert.ToString(value, CultureInfo.InvariantCulture) != Convert.ToString(match.Value, CultureInfo.InvariantCulture))
                return false;
        }

        return true;
    }
}
