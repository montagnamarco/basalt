using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// Decides which edits a running program can take. Roslyn's own analyzer for this is internal, so the rule here
/// is deliberately narrow: only the statements inside a Sub, Function or property or event accessor may change,
/// and only when they use nothing the compiler turns into a helper type (a lambda, a state machine, a closure).
/// Everything else is a restart, which is always correct.
/// </summary>
public static class HotReloadChangeAnalyzer
{
    /// <summary>The edit of one body, with the syntax of both versions.</summary>
    private sealed record ChangedBody(MethodBlockBaseSyntax Old, MethodBlockBaseSyntax New);

    /// <summary>
    /// Compares the compilation the program runs with the current one of the same project.
    /// </summary>
    /// <exception cref="NotSupportedException">The compilations are not Visual Basic.</exception>
    public static HotReloadAnalysis Analyze(Compilation oldCompilation, Compilation newCompilation, CancellationToken ct)
    {
        if (oldCompilation is not VisualBasicCompilation || newCompilation is not VisualBasicCompilation)
            throw new NotSupportedException("Hot reload applies to Visual Basic projects.");

        if (HotReloadCompilationInputs.Differ(oldCompilation, newCompilation, ct))
            return HotReloadAnalysis.Restart(HotReloadRestartReason.ReferencesOrOptionsChanged);

        var oldTrees = TreesByKey(oldCompilation);
        var newTrees = TreesByKey(newCompilation);

        if (!oldTrees.Keys.ToHashSet().SetEquals(newTrees.Keys))
            return HotReloadAnalysis.Restart(HotReloadRestartReason.DocumentsAddedOrRemoved);

        var changedBodies = new List<ChangedBody>();

        foreach (var (key, newTree) in newTrees)
        {
            ct.ThrowIfCancellationRequested();

            var oldTree = oldTrees[key];

            if (oldTree.GetText(ct).ContentEquals(newTree.GetText(ct))) continue;

            if (!CollectChangedBodies(oldTree, newTree, changedBodies, ct))
                return HotReloadAnalysis.Restart(HotReloadRestartReason.DeclarationsChanged);
        }

        if (changedBodies.Count == 0) return HotReloadAnalysis.NoChanges;

        if (changedBodies.Any(body => ContainsUnsupportedConstruct(body.Old) || ContainsUnsupportedConstruct(body.New)))
            return HotReloadAnalysis.Restart(HotReloadRestartReason.UnsupportedMethod);

        return CreateEdits(oldCompilation, newCompilation, changedBodies, ct);
    }

    /// <summary>
    /// Trees are matched by file path. A tree with no path, or a path used twice, is keyed by its position, so
    /// that two unnamed trees do not collapse into one.
    /// </summary>
    private static Dictionary<string, SyntaxTree> TreesByKey(Compilation compilation)
    {
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        var position = 0;

        foreach (var tree in compilation.SyntaxTrees)
        {
            var key = string.IsNullOrEmpty(tree.FilePath) ? "#" + position : tree.FilePath;

            if (!trees.TryAdd(key, tree)) trees.Add(key + "#" + position, tree);

            position++;
        }

        return trees;
    }

    /// <summary>
    /// Adds the bodies that differ between the two versions of a file. Returns false when anything outside the
    /// bodies differs, trivia aside.
    /// </summary>
    private static bool CollectChangedBodies(
        SyntaxTree oldTree,
        SyntaxTree newTree,
        List<ChangedBody> changedBodies,
        CancellationToken ct)
    {
        var oldRoot = oldTree.GetRoot(ct);
        var newRoot = newTree.GetRoot(ct);

        var oldBlocks = oldRoot.DescendantNodes().OfType<MethodBlockBaseSyntax>().ToList();
        var newBlocks = newRoot.DescendantNodes().OfType<MethodBlockBaseSyntax>().ToList();

        if (oldBlocks.Count != newBlocks.Count) return false;

        var oldDeclarationTokens = TokensOutsideBodies(oldRoot, oldBlocks);
        var newDeclarationTokens = TokensOutsideBodies(newRoot, newBlocks);

        if (!SameTokens(oldDeclarationTokens, newDeclarationTokens)) return false;

        // With the tokens outside the bodies equal, the blocks pair up in document order.
        for (var index = 0; index < oldBlocks.Count; index++)
        {
            if (SameBody(oldBlocks[index], newBlocks[index])) continue;

            changedBodies.Add(new ChangedBody(oldBlocks[index], newBlocks[index]));
        }

        return true;
    }

    /// <summary>
    /// Every token of the file except those of the statements inside a body. Blocks do not nest in Visual Basic
    /// (a lambda is an expression, not a block), so the body spans are in order and never overlap.
    /// </summary>
    private static List<SyntaxToken> TokensOutsideBodies(SyntaxNode root, List<MethodBlockBaseSyntax> blocks)
    {
        var bodySpans = blocks
            .Where(block => block.Statements.Count > 0)
            .Select(block => block.Statements.Span)
            .ToList();

        var tokens = new List<SyntaxToken>();
        var spanIndex = 0;

        foreach (var token in root.DescendantTokens())
        {
            while (spanIndex < bodySpans.Count && bodySpans[spanIndex].End <= token.SpanStart) spanIndex++;

            var insideBody = spanIndex < bodySpans.Count && bodySpans[spanIndex].Contains(token.SpanStart);

            if (!insideBody) tokens.Add(token);
        }

        return tokens;
    }

    /// <summary>
    /// Whether the statements are the same. The tokens alone are not enough: a colon and a line break between
    /// statements are trivia, so "If x Then a : b" and the same with b on its own line have the same tokens and
    /// run differently.
    /// </summary>
    private static bool SameBody(MethodBlockBaseSyntax oldBlock, MethodBlockBaseSyntax newBlock)
    {
        if (!SameTokens(BodyTokens(oldBlock), BodyTokens(newBlock))) return false;

        return SyntaxFactory.AreEquivalent(oldBlock, newBlock, topLevel: false);
    }

    private static List<SyntaxToken> BodyTokens(MethodBlockBaseSyntax block)
    {
        if (block.Statements.Count == 0) return [];

        return block.DescendantTokens(block.Statements.Span).ToList();
    }

    /// <summary>Whether the tokens read the same, comments, spaces and line breaks aside.</summary>
    private static bool SameTokens(List<SyntaxToken> first, List<SyntaxToken> second)
    {
        if (first.Count != second.Count) return false;

        for (var index = 0; index < first.Count; index++)
        {
            if (first[index].RawKind != second[index].RawKind) return false;
            if (first[index].Text != second[index].Text) return false;
        }

        return true;
    }

    /// <summary>
    /// Constructors and operators, generic code, and the constructs the compiler lowers to helper types or
    /// state machines: the delta would have to add or reshape types, which a running program cannot take.
    /// </summary>
    private static bool ContainsUnsupportedConstruct(MethodBlockBaseSyntax block)
    {
        if (block is ConstructorBlockSyntax or OperatorBlockSyntax) return true;

        if (IsGeneric(block) || IsAsyncOrIterator(block)) return true;

        return block.Statements
            .SelectMany(statement => statement.DescendantNodesAndSelf())
            .Any(IsUnsupportedNode);
    }

    private static bool IsGeneric(MethodBlockBaseSyntax block)
    {
        if (block is MethodBlockSyntax { SubOrFunctionStatement.TypeParameterList: not null }) return true;

        return block.Ancestors()
            .OfType<TypeBlockSyntax>()
            .Any(type => type.BlockStatement.TypeParameterList is not null);
    }

    private static bool IsAsyncOrIterator(MethodBlockBaseSyntax block)
    {
        if (block is not MethodBlockSyntax method) return false;

        return method.SubOrFunctionStatement.Modifiers.Any(modifier =>
            modifier.IsKind(SyntaxKind.AsyncKeyword) || modifier.IsKind(SyntaxKind.IteratorKeyword));
    }

    private static bool IsUnsupportedNode(SyntaxNode node)
    {
        if (node is LambdaExpressionSyntax or QueryExpressionSyntax or AnonymousObjectCreationExpressionSyntax) return true;

        if (node is AwaitExpressionSyntax or YieldStatementSyntax) return true;

        if (node is OnErrorGoToStatementSyntax or OnErrorResumeNextStatementSyntax or ResumeStatementSyntax) return true;

        return node is LocalDeclarationStatementSyntax declaration
            && declaration.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword));
    }

    private static HotReloadAnalysis CreateEdits(
        Compilation oldCompilation,
        Compilation newCompilation,
        List<ChangedBody> changedBodies,
        CancellationToken ct)
    {
        var edits = new List<SemanticEdit>();
        var members = new List<string>();

        foreach (var body in changedBodies)
        {
            ct.ThrowIfCancellationRequested();

            var oldSymbol = SymbolOf(oldCompilation, body.Old, ct);
            var newSymbol = SymbolOf(newCompilation, body.New, ct);

            // Only a file with errors in it leaves a block without a symbol; the caller reports the errors first.
            if (oldSymbol is null || newSymbol is null)
                return HotReloadAnalysis.Restart(HotReloadRestartReason.DeclarationsChanged);

            edits.Add(new SemanticEdit(SemanticEditKind.Update, oldSymbol, newSymbol));
            members.Add(MemberName(newSymbol));
        }

        return new HotReloadAnalysis(edits, members, null);
    }

    private static ISymbol? SymbolOf(Compilation compilation, MethodBlockBaseSyntax block, CancellationToken ct)
    {
        var model = compilation.GetSemanticModel(block.SyntaxTree);

        return model.GetDeclaredSymbol(block.BlockStatement, ct);
    }

    /// <summary>"Type.Member"; an accessor is named after its property or event.</summary>
    private static string MemberName(ISymbol symbol)
    {
        var named = symbol is IMethodSymbol { AssociatedSymbol: { } associated } ? associated : symbol;

        return named.ContainingType.Name + "." + named.Name;
    }
}
