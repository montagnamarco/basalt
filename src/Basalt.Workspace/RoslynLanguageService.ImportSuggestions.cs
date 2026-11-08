using Basalt.Core.Localization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace;

public sealed partial class RoslynLanguageService
{
    private static async Task AddImportSuggestionsAsync(Document document, int position,
        List<QuickAction> actions, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        if (root is not CompilationUnitSyntax unit || text.Length == 0) return;
        while (position > 0 && text[position - 1] is ' ' or '\t') position--;

        var token = ImportTargetAtCaret(unit, position);
        if (token.RawKind == 0) return;

        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (model is null) return;
        if (model.LookupSymbols(token.SpanStart, name: token.ValueText).Any()) return;

        var declarations = await SymbolFinder.FindDeclarationsAsync(document.Project,
            token.ValueText, ignoreCase: true, SymbolFilter.Type, ct).ConfigureAwait(false);
        var candidates = declarations.OfType<INamedTypeSymbol>()
            .Concat(FindUnindexedReferenceTypes(document.Project, model.Compilation, token.ValueText, ct));
        var namespaces = candidates
            .Where(type => type.ContainingType is null
                && !type.ContainingNamespace.IsGlobalNamespace
                && model.Compilation.IsSymbolAccessibleWithin(type, model.Compilation.Assembly))
            .Select(type => type.ContainingNamespace.ToDisplayString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

        foreach (var space in namespaces)
        {
            var title = Localizer.Get(StringKeys.EditorSmartTagAddImport, space);
            actions.Add(new QuickAction(title, CodeAction.Create(title,
                token => AddNamespaceImportAsync(document, space, token), "Basalt.AddImport." + space))
            {
                OriginalSolution = document.Project.Solution,
                ApplicableSpan = token.Span
            });
        }
    }

    private static IEnumerable<INamedTypeSymbol> FindUnindexedReferenceTypes(
        Project project, Compilation compilation, string name, CancellationToken ct)
    {
        // A VB-only workspace can load a C# project reference without C# index
        // services. SymbolFinder skips it, although its assembly is available
        // to the VB compiler. Search only those omitted assemblies, not the framework.
        var solution = project.Solution;
        var outputPaths = solution.GetProjectDependencyGraph()
            .GetProjectsThatThisProjectTransitivelyDependsOn(project.Id)
            .Select(solution.GetProject)
            .OfType<Project>()
            .Where(reference => !reference.SupportsCompilation)
            .SelectMany(reference => new[] { reference.OutputFilePath, reference.OutputRefFilePath })
            .OfType<string>()
            .Select(Path.GetFullPath)
            .ToHashSet(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var assemblies = compilation.References
            .OfType<PortableExecutableReference>()
            .Where(reference => reference.FilePath is not null
                && outputPaths.Contains(Path.GetFullPath(reference.FilePath)))
            .Select(compilation.GetAssemblyOrModuleSymbol)
            .OfType<IAssemblySymbol>();

        foreach (var assembly in assemblies)
        {
            foreach (var type in FindNamespaceTypes(assembly.GlobalNamespace, name, ct))
                yield return type;
        }
    }

    private static IEnumerable<INamedTypeSymbol> FindNamespaceTypes(
        INamespaceSymbol root, string name, CancellationToken ct)
    {
        var pending = new Stack<INamespaceSymbol>();
        pending.Push(root);
        while (pending.TryPop(out var space))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var type in space.GetTypeMembers())
            {
                if (string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase)) yield return type;
            }

            foreach (var child in space.GetNamespaceMembers()) pending.Push(child);
        }
    }

    private static SyntaxToken ImportTargetAtCaret(CompilationUnitSyntax root, int position)
    {
        var token = root.FindToken(Math.Max(0, position - 1), findInsideTrivia: true);
        if (token.IsKind(SyntaxKind.IdentifierToken)
            && token.SpanStart <= position && position <= token.Span.End
            && CanSuggestImport(token)) return token;

        // Prefer the name being typed inside an argument. The receiver is a
        // fallback for the dot, member name or closing parenthesis only.
        var receiver = QuickActionReceiver(token, position);
        if (receiver is not { } span) return default;

        token = root.FindToken(span.Start, findInsideTrivia: true);
        return token.IsKind(SyntaxKind.IdentifierToken) && CanSuggestImport(token) ? token : default;
    }

    private static bool CanSuggestImport(SyntaxToken token)
    {
        if (token.Parent?.FirstAncestorOrSelf<ImportsStatementSyntax>() is not null
            || token.Parent?.FirstAncestorOrSelf<DirectiveTriviaSyntax>() is not null) return false;
        if (token.Parent is SimpleNameSyntax name)
        {
            if (name.Parent is QualifiedNameSyntax) return false;
            if (name.Parent is MemberAccessExpressionSyntax access && ReferenceEquals(access.Name, name)) return false;
            return true;
        }

        // An unfinished declaration is parsed as skipped identifiers rather
        // than a resolvable expression. Imports must remain available while typing it.
        return token.Parent is SkippedTokensTriviaSyntax
            || token.Parent?.FirstAncestorOrSelf<IncompleteMemberSyntax>() is not null;
    }

    private static async Task<Document> AddNamespaceImportAsync(Document document, string space, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        if (root is null) return document;

        var generator = SyntaxGenerator.GetGenerator(document);
        var import = generator.NamespaceImportDeclaration(space).WithAdditionalAnnotations(Formatter.Annotation);
        var updated = document.WithSyntaxRoot(generator.AddNamespaceImports(root, import));
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        var newLine = text.ToString().Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var options = (await document.GetOptionsAsync(ct).ConfigureAwait(false))
            .WithChangedOption(FormattingOptions.NewLine, LanguageNames.VisualBasic, newLine);
        return await Formatter.FormatAsync(updated, Formatter.Annotation, options, ct).ConfigureAwait(false);
    }
}
