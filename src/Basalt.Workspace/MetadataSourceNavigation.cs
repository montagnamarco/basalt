using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Basalt.Core.Localization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace;

/// <summary>Materializes read-only VB declarations for symbols whose source is unavailable.</summary>
internal sealed class MetadataSourceNavigation : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "basalt-metadata", Guid.NewGuid().ToString("N"));
    private readonly ConcurrentDictionary<string, Document> _documents = new(PathIdentity.Comparer);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    internal bool Contains(string path) => _documents.ContainsKey(path);

    internal Document? GetDocument(string path) =>
        _documents.TryGetValue(path, out var document) ? document : null;

    internal async Task<(string FilePath, int Line, int Column)?> NavigateAsync(
        Document context, ISymbol symbol, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        return await Task.Run(() => CreateTargetAsync(context, symbol, linked.Token), linked.Token)
            .ConfigureAwait(false);
    }

    private async Task<(string FilePath, int Line, int Column)?> CreateTargetAsync(
        Document context, ISymbol selected, CancellationToken cancellationToken)
    {
        selected = NormalizeSymbol(selected);
        var type = selected as INamedTypeSymbol ?? selected.ContainingType;
        if (type is null || selected.GetDocumentationCommentId() is not { } selectedId) return null;

        while (type.ContainingType is { } containingType) type = containingType;
        type = type.OriginalDefinition;

        var document = await GetOrPublishDocumentAsync(CreateDocument(context, type, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var target = await FindDeclarationAsync(document, selectedId, selected.Name, cancellationToken)
            .ConfigureAwait(false);
        if (target is null) return null;

        cancellationToken.ThrowIfCancellationRequested();
        return (document.FilePath!, target.Value.Line, target.Value.Column);
    }

    private Document CreateDocument(Document context, INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        var generator = SyntaxGenerator.GetGenerator(context);
        var declaration = generator.Declaration(type);
        var namespaceName = type.ContainingNamespace.IsGlobalNamespace
            ? "Global"
            : "Global." + type.ContainingNamespace.ToDisplayString();
        var namespaceDeclaration = SyntaxFactory.NamespaceBlock(
            SyntaxFactory.NamespaceStatement(SyntaxFactory.ParseName(namespaceName)),
            SyntaxFactory.SingletonList((StatementSyntax)declaration));
        var root = generator.CompilationUnit(namespaceDeclaration);
        root = Formatter.Format(root, context.Project.Solution.Workspace, cancellationToken: cancellationToken);

        var assembly = type.ContainingAssembly.Identity.ToString();
        var header = "' " + Localizer.Get(StringKeys.MetadataSourceHeader, assembly) + Environment.NewLine;
        var text = SourceText.From(header + root.ToFullString(), Encoding.UTF8);
        // Standalone requests create detached scratch projects. Their transient
        // ids must not create a new reference tab for every repeated F12.
        var contextIdentity = context.Project.FilePath is null ? "standalone" : context.Project.Id.ToString();
        var identity = contextIdentity + ":" + assembly + ":" + type.GetDocumentationCommentId();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var name = "Metadata." + string.Concat(type.Name.Where(character => char.IsLetterOrDigit(character) || character == '_')) + ".vb";
        var path = Path.Combine(_directory, hash, name);
        return context.Project.AddDocument(name, text, filePath: path);
    }

    private static ISymbol NormalizeSymbol(ISymbol symbol)
    {
        if (symbol is IMethodSymbol { ReducedFrom: { } reduced }) symbol = reduced;
        if (symbol is IParameterSymbol or ITypeParameterSymbol) symbol = symbol.ContainingSymbol;

        return symbol.OriginalDefinition;
    }

    private static async Task<(int Line, int Column)?> FindDeclarationAsync(
        Document document, string selectedId, string name, CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || model is null) return null;

        foreach (var node in root.DescendantNodesAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var symbol = model.GetDeclaredSymbol(node, cancellationToken);
            if (symbol?.GetDocumentationCommentId() != selectedId) continue;

            var token = node.DescendantTokens().FirstOrDefault(candidate =>
                candidate.ValueText == name
                || name == ".ctor" && candidate.IsKind(SyntaxKind.NewKeyword));
            var position = token.RawKind == 0 ? node.SpanStart : token.SpanStart;
            var line = root.SyntaxTree.GetLineSpan(new TextSpan(position, 0), cancellationToken).StartLinePosition;
            return (line.Line + 1, line.Character + 1);
        }

        return null;
    }

    private async Task<Document> GetOrPublishDocumentAsync(Document document, CancellationToken cancellationToken)
    {
        var path = document.FilePath!;
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_documents.TryGetValue(path, out var published)) return published;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _documents[path] = document;
            return document;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _ = Task.Run(DeleteGeneratedFilesAsync);
    }

    private async Task DeleteGeneratedFilesAsync()
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _documents.Clear();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A reader may still hold a generated file while the window closes.
        }
        catch (UnauthorizedAccessException)
        {
            // Cache cleanup must not prevent the language service from closing.
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
