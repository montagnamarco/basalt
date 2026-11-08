using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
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

        var used = UsedImportTargets(root, model, ct);

        var kept = imports
            .Where(import => IsUsed(import, used, model, ct))
            .ToList();

        var removed = imports.Count - kept.Count;
        var original = text.ToString();
        var lineEnding = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        // Keep comments and preprocessor directives when removing a statement.
        // Rebuilding a text block from statement.ToString() silently discards the
        // trivia between imports, including the user's explanations.
        var prunedRoot = RemoveUnusedImports(unit, kept);
        var prunedDocument = document.WithSyntaxRoot(prunedRoot);
        var pruned = await prunedDocument.GetTextAsync(ct).ConfigureAwait(false);

        // Roslyn reads sorting and grouping options from the document's editorconfig.
        var organized = kept.Count == 0
            ? pruned
            : await OrganizeAsync(prunedDocument, lineEnding, ct).ConfigureAwait(false);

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

    private static CompilationUnitSyntax RemoveUnusedImports(
        CompilationUnitSyntax unit, IReadOnlyList<ImportsStatementSyntax> kept)
    {
        var removedIndices = Enumerable.Range(0, unit.Imports.Count)
            .Where(index => !kept.Contains(unit.Imports[index]))
            .ToArray();
        var prepared = unit.ReplaceNodes(removedIndices.Select(index => unit.Imports[index]),
            (statement, _) => statement
                .WithLeadingTrivia(KeepMeaningfulTrivia(statement.GetLeadingTrivia()))
                .WithTrailingTrivia(KeepMeaningfulTrivia(statement.GetTrailingTrivia())));

        // Plain removed lines should disappear; comments and directives retain
        // their surrounding line endings so they cannot merge with code.
        return prepared.RemoveNodes(removedIndices.Select(index => prepared.Imports[index]),
            SyntaxRemoveOptions.KeepExteriorTrivia | SyntaxRemoveOptions.KeepUnbalancedDirectives)!;
    }

    private static SyntaxTriviaList KeepMeaningfulTrivia(SyntaxTriviaList trivia) =>
        trivia.Any(item => !item.IsKind(SyntaxKind.WhitespaceTrivia) && !item.IsKind(SyntaxKind.EndOfLineTrivia))
            ? trivia
            : default;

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
    /// Every namespace or type needed by the symbols referenced in the file.
    ///
    /// Taken from the symbols the names bind to rather than from the text: a
    /// namespace can be used without ever being written out.
    /// </summary>
    private static HashSet<ISymbol> UsedImportTargets(
        SyntaxNode root, SemanticModel model, CancellationToken ct)
    {
        var used = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var node in root.DescendantNodes())
        {
            ct.ThrowIfCancellationRequested();

            // Inside the imports themselves nothing counts as a use.
            if (node.FirstAncestorOrSelf<ImportsStatementSyntax>() is not null) continue;

            if (node is not SimpleNameSyntax and not MemberAccessExpressionSyntax) continue;

            var symbol = model.GetSymbolInfo(node, ct).Symbol
                      ?? model.GetSymbolInfo(node, ct).CandidateSymbols.FirstOrDefault();

            if (symbol is null) continue;

            for (var target = symbol; target is not null; target = target.ContainingSymbol)
            {
                used.Add(target);
            }
        }

        AddQueryImportTargets(root, model, ct, used);
        return used;
    }

    private static void AddQueryImportTargets(SyntaxNode root, SemanticModel model,
        CancellationToken ct, HashSet<ISymbol> used)
    {
        foreach (var query in root.DescendantNodes().OfType<QueryExpressionSyntax>())
        {
            var operation = model.GetOperation(query, ct);
            if (operation is null) continue;

            // LINQ query operators have no method-name syntax. Their translated
            // invocation operations carry the imports that ordinary names cannot reveal.
            var pending = new Stack<IOperation>();
            pending.Push(operation);
            while (pending.TryPop(out var current))
            {
                ct.ThrowIfCancellationRequested();
                if (current is IInvocationOperation invocation)
                {
                    for (ISymbol? target = invocation.TargetMethod; target is not null; target = target.ContainingSymbol)
                        used.Add(target);
                }

                foreach (var child in current.ChildOperations) pending.Push(child);
            }
        }
    }

    /// <summary>
    /// Whether an import binds to a used namespace or type.
    ///
    /// An alias or an XML namespace is always kept: what it stands for is not
    /// a namespace this can check, and dropping one would change the code.
    /// </summary>
    private static bool IsUsed(ImportsStatementSyntax import, HashSet<ISymbol> used,
        SemanticModel model, CancellationToken ct)
    {
        foreach (var clause in import.ImportsClauses)
        {
            if (clause is not SimpleImportsClauseSyntax { Alias: null } simple) return true;

            // VB imports can name a type (Math.Abs) and contain escaped identifiers.
            // Comparing source spelling to namespace strings drops those required imports.
            var target = model.GetSymbolInfo(simple.Name, ct).Symbol;
            if (target is null || used.Contains(target)) return true;

            // Imports binds to a merged compilation namespace, while a used
            // member can belong to one assembly's constituent namespace.
            if (target is INamespaceSymbol space && space.ConstituentNamespaces.Any(used.Contains)) return true;
        }

        return false;
    }
}
