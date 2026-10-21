using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace.Refactoring;

/// <summary>
/// Tidying the Imports at the top of a file.
///
/// Removing the unused imports is written here rather than taken from Roslyn:
/// without an analyser configured it reports no diagnostic for an unused
/// import, so there is no code fix to offer (verified by asking for the quick
/// actions on one). Sorting and grouping what remains is Roslyn's own
/// Organize Imports, so it follows the .editorconfig exactly as Visual Studio does.
/// </summary>
public sealed class ImportsRefactoring
{
    private const string Title = "Sort and Remove Imports";

    private readonly Solution _solution;

    public ImportsRefactoring(Solution solution) => _solution = solution;

    public async Task<RefactoringPreview> PreviewAsync(
        string filePath, CancellationToken ct = default)
    {
        var document = _solution.Projects
            .SelectMany(p => p.Documents)
            .FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.Ordinal));

        if (document is null)
            return RefactoringPreview.Refused(Title, "That file is not part of the solution.");

        if (document.Project.Language != LanguageNames.VisualBasic)
        {
            return RefactoringPreview.Refused(
                Title, "Tidying imports is only supported in Visual Basic so far.");
        }

        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);

        if (root is not CompilationUnitSyntax unit || model is null)
            return RefactoringPreview.Refused(Title, "The file could not be read.");

        var imports = unit.Imports.ToList();

        if (imports.Count == 0)
            return RefactoringPreview.Refused(Title, "This file has no imports.");

        var used = UsedNamespaces(root, model, ct);

        var kept = imports
            .Where(i => IsUsed(i, used))
            .ToList();

        var removed = imports.Count - kept.Count;
        var original = text.ToString();
        var lineEnding = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        // From the first import to the end of the last, so what sits between
        // them goes too, and what surrounds them is untouched.
        var block = TextSpan.FromBounds(imports[0].SpanStart, imports[^1].Span.End);
        var pruned = text.Replace(block, string.Join(lineEnding, kept.Select(k => k.ToString().TrimEnd())));

        // The order and the groups are Roslyn's own, read from the document's options: the user's
        // defaults from Settings, or the solution's .editorconfig where it says otherwise. A homemade
        // ordering put every namespace but System in one group, where Visual Studio separates them
        // by their first identifier.
        var organized = kept.Count == 0
            ? pruned
            : await OrganizeAsync(document.WithText(pruned), lineEnding, ct).ConfigureAwait(false);

        var updated = organized.ToString();

        if (removed == 0 && string.Equals(updated, original, StringComparison.Ordinal))
            return RefactoringPreview.Refused(Title, "The imports are already tidy.");

        var reordered = !string.Equals(updated, pruned.ToString(), StringComparison.Ordinal);

        var summary = removed > 0
            ? $"Remove {removed} unused import{(removed == 1 ? "" : "s")}"
              + (reordered ? " and sort the rest" : "")
            : "Sort the imports";

        return new RefactoringPreview(
            summary, [new FileChangePreview(filePath, text.ToString(), updated)]);
    }

    /// <summary>
    /// Roslyn's Organize Imports on a document, with the line endings of the imports block put back
    /// to the file's own: Roslyn inserts group separators with the platform's default line ending
    /// unless an .editorconfig names one, which would mix endings in a file that has one kind.
    /// </summary>
    private static async Task<SourceText> OrganizeAsync(Document document, string lineEnding, CancellationToken ct)
    {
        var organized = await Formatter.OrganizeImportsAsync(document, ct).ConfigureAwait(false);
        var root = await organized.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var text = await organized.GetTextAsync(ct).ConfigureAwait(false);

        if (root is not CompilationUnitSyntax { Imports.Count: > 0 } unit) return text;

        var block = TextSpan.FromBounds(unit.Imports[0].SpanStart, unit.Imports[^1].Span.End);
        var normalized = text.ToString(block).Replace("\r\n", "\n", StringComparison.Ordinal);

        return text.Replace(block, normalized.Replace("\n", lineEnding, StringComparison.Ordinal));
    }

    /// <summary>
    /// Every namespace something in the file actually refers to.
    ///
    /// Taken from the symbols the names bind to rather than from the text: a
    /// namespace can be used without ever being written out.
    /// </summary>
    private static HashSet<string> UsedNamespaces(
        SyntaxNode root, SemanticModel model, CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in root.DescendantNodes())
        {
            ct.ThrowIfCancellationRequested();

            // Inside the imports themselves nothing counts as a use.
            if (node.FirstAncestorOrSelf<ImportsStatementSyntax>() is not null) continue;

            if (node is not SimpleNameSyntax and not MemberAccessExpressionSyntax) continue;

            var symbol = model.GetSymbolInfo(node, ct).Symbol
                      ?? model.GetSymbolInfo(node, ct).CandidateSymbols.FirstOrDefault();

            if (symbol is null) continue;

            for (var ns = symbol.ContainingNamespace; ns is { IsGlobalNamespace: false };
                 ns = ns.ContainingNamespace)
            {
                used.Add(ns.ToDisplayString());
            }
        }

        return used;
    }

    /// <summary>
    /// Whether an import is one of the used namespaces.
    ///
    /// An alias or an XML namespace is always kept: what it stands for is not
    /// a namespace this can check, and dropping one would change the code.
    /// </summary>
    private static bool IsUsed(ImportsStatementSyntax import, HashSet<string> used)
    {
        foreach (var clause in import.ImportsClauses)
        {
            if (clause is not SimpleImportsClauseSyntax { Alias: null } simple) return true;

            if (used.Contains(simple.Name.ToString())) return true;
        }

        return false;
    }
}
