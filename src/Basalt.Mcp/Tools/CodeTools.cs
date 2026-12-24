using System.Text;
using System.Text.Json.Nodes;
using Basalt.Extensibility;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>
/// Questions about code, answered by the IDE's language providers: Visual
/// Basic through Roslyn, and the Razor templates through the same parser and
/// mappings the editor uses.
/// </summary>
internal sealed class CodeTools(WorkspaceSession session)
{
    private const int MaxLocations = 300;
    private const int MaxCompletions = 100;

    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("document_symbols", "Outline a file",
            "List the types and members a file declares, nested, with their line ranges.",
            Schema.Object([Schema.Path()], "path"), OutlineAsync);

        yield return AtPosition("go_to_definition", "Go to definition",
            "Find where the symbol at a position is declared. Works in .vb files and in Razor templates.",
            DefinitionAsync);

        yield return AtPosition("find_references", "Find references",
            "Find every use of the symbol at a position across the solution, declaration included.",
            ReferencesAsync);

        yield return AtPosition("hover", "Describe a symbol",
            "Get the signature and documentation of the symbol at a position.",
            HoverAsync);

        yield return AtPosition("signature_help", "Show call signatures",
            "Get the overloads and parameters of the call whose argument list contains the position "
          + "(give the column just after the opening parenthesis or a comma).",
            SignaturesAsync);

        yield return AtPosition("completions", "List completions",
            "List what could be written at a position, for example the members after a dot (give the column just after it).",
            CompletionsAsync);
    }

    private McpTool AtPosition(
        string name, string title, string description,
        Func<LanguageDocument, ILanguageProvider, int, CancellationToken, Task<string>> answer) =>
        new(name, title, description, TextPosition.Schema(), async (arguments, progress, ct) =>
        {
            var (document, language) = await OpenAsync(arguments, progress, ct).ConfigureAwait(false);
            var position = TextPosition.Find(document.Text, arguments);

            return new McpToolResult(await answer(document, language, position, ct).ConfigureAwait(false));
        });

    private async Task<(LanguageDocument Document, ILanguageProvider Language)> OpenAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        if (!session.IsLoaded) progress.Report("Loading the solution");
        return await session.OpenDocumentAsync(arguments.Text("path"), ct).ConfigureAwait(false);
    }

    private async Task<McpToolResult> OutlineAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        var (document, language) = await OpenAsync(arguments, progress, ct).ConfigureAwait(false);
        var symbols = await Navigation(language).GetDocumentSymbolsAsync(document, ct).ConfigureAwait(false);

        var text = new StringBuilder();
        Append(symbols, depth: 0);

        return new McpToolResult(text.Length == 0 ? "The file declares nothing." : text.ToString());

        void Append(IReadOnlyList<DocumentSymbol> level, int depth)
        {
            foreach (var symbol in level)
            {
                text.Append(' ', depth * 2)
                    .Append($"{symbol.Kind} {symbol.Name}{symbol.Detail}  ")
                    .Append($"lines {symbol.Range.Start.Line}-{symbol.Range.End.Line}\n");

                Append(symbol.Children, depth + 1);
            }
        }
    }

    private async Task<string> DefinitionAsync(
        LanguageDocument document, ILanguageProvider language, int position, CancellationToken ct)
    {
        var found = await Navigation(language).GoToDefinitionAsync(document, position, ct).ConfigureAwait(false);

        if (found is null) return "No definition was found at that position.";

        return session.IsVisible(found.FilePath)
            ? await DescribeAsync([found], ct).ConfigureAwait(false)
            : "The symbol is declared outside the workspace, in a library. Use hover for its signature.";
    }

    private async Task<string> ReferencesAsync(
        LanguageDocument document, ILanguageProvider language, int position, CancellationToken ct)
    {
        var found = await Navigation(language).FindReferencesAsync(document, position, ct).ConfigureAwait(false);

        // What the build generates under obj repeats a use that is listed where it was written.
        var visible = found.Where(location => session.IsVisible(location.FilePath) && !IsGenerated(location.FilePath)).ToList();

        return visible.Count == 0
            ? "No references were found."
            : $"{visible.Count} reference(s):\n{await DescribeAsync(visible, ct).ConfigureAwait(false)}";
    }

    private static async Task<string> HoverAsync(
        LanguageDocument document, ILanguageProvider language, int position, CancellationToken ct)
    {
        var info = await Navigation(language).GetQuickInfoAsync(document, position, ct).ConfigureAwait(false);

        if (info is null) return "There is nothing to describe at that position.";

        return info.Documentation is { Length: > 0 } documentation
            ? $"{info.Signature}\n\n{documentation}"
            : info.Signature;
    }

    private static async Task<string> SignaturesAsync(
        LanguageDocument document, ILanguageProvider language, int position, CancellationToken ct)
    {
        var help = language.Completion is { } provider
            ? await provider.GetSignatureHelpAsync(document, position, ct).ConfigureAwait(false)
            : null;

        if (help is null || help.Signatures.Count == 0) return "The position is not inside a call's arguments.";

        var text = new StringBuilder($"Argument {help.ActiveParameter + 1} is being written.\n");

        foreach (var signature in help.Signatures)
        {
            text.Append("- ").Append(signature.Signature).Append('\n');
            if (signature.Documentation is { Length: > 0 } documentation) text.Append("  ").Append(documentation).Append('\n');
        }

        return text.ToString();
    }

    private static async Task<string> CompletionsAsync(
        LanguageDocument document, ILanguageProvider language, int position, CancellationToken ct)
    {
        if (language.Completion is not { } provider) return "There are no completions for this kind of file.";

        var items = await provider.GetCompletionsAsync(document, position, ct).ConfigureAwait(false);
        if (items.Count == 0) return "Nothing can be completed there.";

        // What has been typed already narrows the list, as it does in the editor.
        var typed = TextPosition.WordBefore(document.Text, position);

        var matching = items
            .Where(item => item.DisplayText.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var text = string.Join('\n', matching.Take(MaxCompletions).Select(item => $"{item.Kind} {item.DisplayText}"));

        return matching.Count > MaxCompletions
            ? $"{text}\n({matching.Count - MaxCompletions} more; write the first letters to narrow the list)"
            : text;
    }

    private static INavigationProvider Navigation(ILanguageProvider language) =>
        language.Navigation
        ?? throw new AiToolException($"{language.Identity.DisplayName} files have no code navigation.");

    private bool IsGenerated(string path) =>
        session.RelativeOf(path).Split('/').Contains("obj", StringComparer.OrdinalIgnoreCase);

    /// <summary>Each place as "path:line:column: the line", which saves reading the file to understand it.</summary>
    private async Task<string> DescribeAsync(IReadOnlyList<SourceLocation> locations, CancellationToken ct)
    {
        var text = new StringBuilder();

        foreach (var file in locations.Take(MaxLocations).GroupBy(location => location.FilePath))
        {
            var lines = File.Exists(file.Key)
                ? (await session.ReadTextAsync(file.Key, ct).ConfigureAwait(false)).Split('\n')
                : [];

            foreach (var location in file)
            {
                var (line, column) = (location.Range.Start.Line, location.Range.Start.Column);
                var content = line <= lines.Length ? lines[line - 1].Trim() : "";

                text.Append($"{session.RelativeOf(file.Key)}:{line}:{column}: ")
                    .Append(AiText.Truncate(content, 200, "…"))
                    .Append('\n');
            }
        }

        if (locations.Count > MaxLocations) text.Append($"({locations.Count - MaxLocations} more)\n");

        return text.ToString();
    }
}
