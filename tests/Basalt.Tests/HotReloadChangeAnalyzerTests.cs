using Basalt.Workspace.HotReload;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

/// <summary>
/// Which edits hot reload takes: the statements inside a Sub, Function or accessor, and nothing else. The rule is
/// narrow on purpose, so each case here is a restart the runtime would otherwise have refused, or a delta Roslyn
/// would have failed on after the user waited for it.
/// </summary>
public sealed class HotReloadChangeAnalyzerTests
{
    private const string Original = """
        Public Class Calculator
            Private _offset As Integer = 1

            Public Function Compute(x As Integer) As Integer
                Return x + 1
            End Function

            Public ReadOnly Property Total As Integer
                Get
                    Return 10
                End Get
            End Property
        End Class
        """;

    private static HotReloadAnalysis Analyze(string before, string after) =>
        HotReloadChangeAnalyzer.Analyze(
            HotReloadTestSupport.Compile(before),
            HotReloadTestSupport.Compile(after),
            CancellationToken.None);

    [Fact]
    public void AnEditedMethodBodyIsOneUpdate()
    {
        var analysis = Analyze(Original, Original.Replace("Return x + 1", "Return x + 2"));

        Assert.Null(analysis.RestartReason);
        Assert.Single(analysis.Edits);
        Assert.Equal(["Calculator.Compute"], analysis.UpdatedMembers);
    }

    [Fact]
    public void AnEditedPropertyGetterIsOneUpdateNamedAfterTheProperty()
    {
        var analysis = Analyze(Original, Original.Replace("Return 10", "Return 11"));

        Assert.Null(analysis.RestartReason);
        Assert.Single(analysis.Edits);
        Assert.Equal(["Calculator.Total"], analysis.UpdatedMembers);
    }

    [Fact]
    public void ACommentOutsideAndInsideBodiesChangesNothing()
    {
        var edited = "' Added above the class" + Environment.NewLine
            + Original.Replace("Return x + 1", "' now documented" + Environment.NewLine + "        Return x + 1");

        var analysis = Analyze(Original, edited);

        Assert.False(analysis.HasChanges);
    }

    [Fact]
    public void ASignatureChangeIsADeclarationChange()
    {
        var analysis = Analyze(Original, Original.Replace("x As Integer", "x As Long"));

        Assert.Equal(HotReloadRestartReason.DeclarationsChanged, analysis.RestartReason);
    }

    [Fact]
    public void AFieldInitializerIsADeclarationNotABody()
    {
        var analysis = Analyze(Original, Original.Replace("= 1", "= 2"));

        Assert.Equal(HotReloadRestartReason.DeclarationsChanged, analysis.RestartReason);
    }

    [Fact]
    public void ANewMethodIsADeclarationChange()
    {
        var added = Original.Replace(
            "    Public ReadOnly Property",
            "    Public Sub Reset()\n    End Sub\n\n    Public ReadOnly Property");

        Assert.Equal(HotReloadRestartReason.DeclarationsChanged, Analyze(Original, added).RestartReason);
    }

    [Fact]
    public void ADocumentAddedOrRemovedNeedsARestart()
    {
        var one = HotReloadTestSupport.Compile(Original);
        var two = one.AddSyntaxTrees(VisualBasicSyntaxTree.ParseText("Public Class Other\nEnd Class", path: "Other.vb"));

        Assert.Equal(
            HotReloadRestartReason.DocumentsAddedOrRemoved,
            HotReloadChangeAnalyzer.Analyze(one, two, CancellationToken.None).RestartReason);
        Assert.Equal(
            HotReloadRestartReason.DocumentsAddedOrRemoved,
            HotReloadChangeAnalyzer.Analyze(two, one, CancellationToken.None).RestartReason);
    }

    [Theory]
    [InlineData("Dim add = Function(a As Integer) a + x\n        Return add(1)")]
    [InlineData("Return (From n In New Integer() {1, 2} Where n > x Select n).Sum()")]
    [InlineData("Dim pair = New With {.First = x}\n        Return pair.First")]
    [InlineData("Static calls As Integer\n        calls += 1\n        Return calls")]
    [InlineData("On Error Resume Next\n        Return x")]
    public void AConstructThatNeedsAHelperTypeNeedsARestart(string body)
    {
        var analysis = Analyze(Original, Original.Replace("Return x + 1", body));

        Assert.Equal(HotReloadRestartReason.UnsupportedMethod, analysis.RestartReason);
    }

    [Fact]
    public void ALambdaTakenOutOfAMethodStillNeedsARestart()
    {
        // The old version counts too: the program may hold a delegate to the closure that is going away.
        var withLambda = Original.Replace("Return x + 1", "Return (Function() x)()");

        Assert.Equal(HotReloadRestartReason.UnsupportedMethod, Analyze(withLambda, Original).RestartReason);
    }

    [Fact]
    public void AnIteratorOrAsyncMethodNeedsARestart()
    {
        const string iterator = """
            Public Class Source
                Public Iterator Function Numbers() As System.Collections.Generic.IEnumerable(Of Integer)
                    Yield 1
                End Function
            End Class
            """;

        Assert.Equal(
            HotReloadRestartReason.UnsupportedMethod,
            Analyze(iterator, iterator.Replace("Yield 1", "Yield 2")).RestartReason);
    }

    [Fact]
    public void AConstructorBodyNeedsARestart()
    {
        const string withConstructor = """
            Public Class Holder
                Private _value As Integer

                Public Sub New()
                    _value = 1
                End Sub
            End Class
            """;

        Assert.Equal(
            HotReloadRestartReason.UnsupportedMethod,
            Analyze(withConstructor, withConstructor.Replace("= 1", "= 2")).RestartReason);
    }

    [Fact]
    public void AGenericMethodOrTypeNeedsARestart()
    {
        const string genericMethod = """
            Public Class Maker
                Public Function Make(Of T)(value As T) As T
                    Return value
                End Function
            End Class
            """;
        const string genericType = """
            Public Class Box(Of T)
                Public Function Count() As Integer
                    Return 1
                End Function
            End Class
            """;

        Assert.Equal(
            HotReloadRestartReason.UnsupportedMethod,
            Analyze(genericMethod, genericMethod.Replace("Return value", "Return Nothing")).RestartReason);
        Assert.Equal(
            HotReloadRestartReason.UnsupportedMethod,
            Analyze(genericType, genericType.Replace("Return 1", "Return 2")).RestartReason);
    }

    [Fact]
    public void AColonBetweenStatementsIsNotTheSameAsALineBreak()
    {
        // The tokens are the same; only the trivia differs, and with it which statements the If governs.
        const string governed = """
            Public Class Flow
                Public Function Run(x As Integer) As Integer
                    Dim total As Integer = 0
                    If x > 0 Then total = 1 : total = total + 1
                    Return total
                End Function
            End Class
            """;
        var split = governed.Replace(" : total", "\n        total");

        var analysis = Analyze(governed, split);

        Assert.Null(analysis.RestartReason);
        Assert.Equal(["Flow.Run"], analysis.UpdatedMembers);
    }

    [Fact]
    public void AChangedCompilerOptionNeedsARestart()
    {
        var before = HotReloadTestSupport.Compile(Original);
        var options = (VisualBasicCompilationOptions)before.Options;
        var strict = before.WithOptions(options.WithOptionStrict(OptionStrict.On));

        Assert.Equal(
            HotReloadRestartReason.ReferencesOrOptionsChanged,
            HotReloadChangeAnalyzer.Analyze(before, strict, CancellationToken.None).RestartReason);
    }

    [Fact]
    public void ADifferentConstantNeedsARestart()
    {
        var before = HotReloadTestSupport.Compile(Original);
        var options = (VisualBasicCompilationOptions)before.Options;
        var parseOptions = VisualBasicParseOptions.Default.WithPreprocessorSymbols(new KeyValuePair<string, object>("FEATURE", 1));
        var changed = before.WithOptions(options.WithParseOptions(parseOptions));

        Assert.Equal(
            HotReloadRestartReason.ReferencesOrOptionsChanged,
            HotReloadChangeAnalyzer.Analyze(before, changed, CancellationToken.None).RestartReason);
    }

    [Fact]
    public void AnotherReferenceNeedsARestart()
    {
        var before = HotReloadTestSupport.Compile(Original);
        var more = before.AddReferences(MetadataReference.CreateFromFile(typeof(HotReloadChangeAnalyzer).Assembly.Location));

        Assert.Equal(
            HotReloadRestartReason.ReferencesOrOptionsChanged,
            HotReloadChangeAnalyzer.Analyze(before, more, CancellationToken.None).RestartReason);
    }

    private const string LibraryBefore = """
        Public Module Library
            Public Function Value() As Integer
                Return 1
            End Function
        End Module
        """;

    private const string AppBefore = """
        Public Module App
            Public Function Compute() As Integer
                Return Library.Value()
            End Function
        End Module
        """;

    /// <summary>The compilations of an app that references a library, before and after the given edits to the two.</summary>
    private static async Task<(Compilation Before, Compilation After)> CompileAppAsync(string libraryAfter, string appAfter)
    {
        using var workspace = new AdhocWorkspace();
        var libraryId = ProjectId.CreateNewId();
        var appId = ProjectId.CreateNewId();
        var libraryDocument = DocumentId.CreateNewId(libraryId);
        var appDocument = DocumentId.CreateNewId(appId);
        var options = new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary, rootNamespace: "");

        var solution = workspace.CurrentSolution
            .AddProject(libraryId, "Library", "Library", LanguageNames.VisualBasic)
            .WithProjectCompilationOptions(libraryId, options)
            .WithProjectMetadataReferences(libraryId, HotReloadTestSupport.References)
            .AddDocument(libraryDocument, "Library.vb", LibraryBefore, filePath: "Library.vb")
            .AddProject(appId, "App", "App", LanguageNames.VisualBasic)
            .WithProjectCompilationOptions(appId, options)
            .WithProjectMetadataReferences(appId, HotReloadTestSupport.References)
            .AddProjectReference(appId, new ProjectReference(libraryId))
            .AddDocument(appDocument, "App.vb", AppBefore, filePath: "App.vb");

        var edited = solution
            .WithDocumentText(libraryDocument, SourceText.From(libraryAfter))
            .WithDocumentText(appDocument, SourceText.From(appAfter));

        var before = await solution.GetProject(appId)!.GetCompilationAsync();
        var after = await edited.GetProject(appId)!.GetCompilationAsync();

        return (before!, after!);
    }

    [Fact]
    public async Task AMethodAddedToAReferencedProjectNeedsARestartEvenWhenTheAppOnlyChangesABody()
    {
        var library = LibraryBefore.Replace(
            "End Module",
            "    Public Function Extra() As Integer\n        Return 2\n    End Function\nEnd Module");

        var (before, after) = await CompileAppAsync(library, AppBefore.Replace("Library.Value()", "Library.Extra()"));

        Assert.Equal(
            HotReloadRestartReason.ReferencesOrOptionsChanged,
            HotReloadChangeAnalyzer.Analyze(before, after, CancellationToken.None).RestartReason);
    }

    [Fact]
    public async Task ABodyEditInTheAppIsStillAnEditWhenTheReferencedProjectIsUntouched()
    {
        var (before, after) = await CompileAppAsync(LibraryBefore, AppBefore.Replace("Library.Value()", "Library.Value() + 1"));

        var analysis = HotReloadChangeAnalyzer.Analyze(before, after, CancellationToken.None);

        Assert.Null(analysis.RestartReason);
        Assert.Equal(["App.Compute"], analysis.UpdatedMembers);
    }
}
