using Basalt.Core.Settings;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// Gives every project of a solution the user's code style as its lowest-priority
/// global config.
///
/// Roslyn applies a global config before any .editorconfig, so a rule the
/// solution's own files set replaces the user's default and everything else
/// keeps it: exactly the precedence Visual Studio has between its Tools >
/// Options and a repository's .editorconfig, without this code reading
/// .editorconfig files itself.
/// </summary>
public static class CodeStyleOverlay
{
    /// <summary>The name the overlay document has, to find it again when the settings change.</summary>
    public const string DocumentName = "Basalt IDE code style";

    /// <summary>
    /// The overlay text for a user's settings, in the two forms a project can get.
    /// </summary>
    /// <param name="Full">Everything: the rules, the naming rules the user chose, the indentation.</param>
    /// <param name="WithoutNaming">The same without the naming rules, for a project whose own files define some.</param>
    public sealed record Config(string Full, string WithoutNaming);

    /// <summary>The overlay for a user's settings.</summary>
    public static Config For(IdeSettings settings) =>
        new(CodeStyleCatalog.GlobalConfig(settings), CodeStyleCatalog.GlobalConfig(settings, includeNaming: false));

    /// <summary>
    /// The solution with the overlay set to <paramref name="config"/> in each Visual Basic project,
    /// replacing the overlay it had.
    /// </summary>
    /// <remarks>
    /// A project whose own files define naming rules gets no naming rules from the user. Roslyn
    /// applies the first rule that matches a symbol and, among rules that are equally specific, which
    /// one is first depends on the rules' names: the user's default could hide the team's. Visual
    /// Studio does the same: once an .editorconfig names a rule, the Options naming styles are ignored.
    /// </remarks>
    public static async Task<Solution> ApplyAsync(Solution solution, Config config, CancellationToken ct = default)
    {
        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.VisualBasic))
        {
            var existing = project.AnalyzerConfigDocuments.FirstOrDefault(d => d.Name == DocumentName);
            var teamNaming = await DefinesNamingRulesAsync(project, ct).ConfigureAwait(false);
            var text = SourceText.From(teamNaming ? config.WithoutNaming : config.Full);

            if (existing is not null)
            {
                solution = solution.WithAnalyzerConfigDocumentText(existing.Id, text);
                continue;
            }

            var directory = Path.GetDirectoryName(project.FilePath) ?? Path.GetTempPath();
            var path = Path.Combine(directory, ".basalt", "ide-code-style.globalconfig");

            solution = solution.AddAnalyzerConfigDocument(
                DocumentId.CreateNewId(project.Id), DocumentName, text, filePath: path);
        }

        return solution;
    }

    // The rules this IDE exported carry its own prefix and say what the user's settings say.
    private static async Task<bool> DefinesNamingRulesAsync(Project project, CancellationToken ct)
    {
        foreach (var document in project.AnalyzerConfigDocuments.Where(d => d.Name != DocumentName))
        {
            var text = await document.GetTextAsync(ct).ConfigureAwait(false);

            foreach (var line in text.Lines)
            {
                var content = line.ToString().TrimStart();

                if (content.StartsWith("dotnet_naming_rule.", StringComparison.Ordinal)
                    && !content.StartsWith("dotnet_naming_rule.basalt_", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
