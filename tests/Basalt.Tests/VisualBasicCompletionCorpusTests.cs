using Basalt.Core.Model;
using Basalt.Workspace;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

/// <summary>Completion in representative Visual Basic editing contexts through the IDE language service.</summary>
public sealed class VisualBasicCompletionCorpusTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-vb-completion-corpus", Guid.NewGuid().ToString("N"));
    private RoslynLanguageService? _service;

    public VisualBasicCompletionCorpusTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task HandlesOffersEventsFromAWithEventsField()
    {
        const string code = """
            Public Class Publisher
                Public Event Changed As System.EventHandler
            End Class

            Public Class Consumer
                Private WithEvents source As New Publisher()

                Private Sub OnChanged(sender As Object, e As System.EventArgs) Handles source.$$
                End Sub
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Changed");
    }

    [Fact]
    public async Task ImplementsOffersTheMembersOfTheSpecifiedInterface()
    {
        const string code = """
            Public Interface IConsumer
                Sub Consume(value As String)
            End Interface

            Public Class Consumer
                Implements IConsumer

                Public Sub Process(value As String) Implements IConsumer.$$
                End Sub
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Consume");
    }

    [Fact]
    public async Task OptionalNamedArgumentCompletionCommitsItsNameAndAssignment()
    {
        const string code = """
            Public Class Canvas
                Private Sub Draw(width As Integer, Optional height As Integer = 10)
                End Sub

                Public Sub Paint()
                    Draw(width:=5, hei$$)
                End Sub
            End Class
            """;

        var (items, source) = await CompleteAsync(code);
        var height = Assert.Single(items, item => item.DisplayText.StartsWith("height", StringComparison.OrdinalIgnoreCase));
        var written = await CommitAsync(height, source);

        Assert.Contains("Draw(width:=5, height:=)", written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenericTypeArgumentOffersAndCommitsAProjectType()
    {
        const string code = """
            Public Class Payload
            End Class

            Public Class Box(Of T)
            End Class

            Public Class Consumer
                Private value As Box(Of Pay$$)
            End Class
            """;

        var (items, source) = await CompleteAsync(code);
        var payload = Assert.Single(items, item => item.DisplayText == "Payload");
        var written = await CommitAsync(payload, source);

        Assert.Contains("Private value As Box(Of Payload)", written);
    }

    [Fact]
    public async Task ImportedExtensionMethodAppearsOnItsReceiver()
    {
        const string code = """
            Imports System.Runtime.CompilerServices

            Public Module TextExtensions
                <Extension>
                Public Function Surround(value As String) As String
                    Return "[" & value & "]"
                End Function
            End Module

            Public Class Consumer
                Public Sub Run()
                    Dim result = "text".$$
                End Sub
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Surround");
    }

    [Fact]
    public async Task LinqRangeVariableOffersItsOwnMembers()
    {
        const string code = """
            Imports System.Linq

            Public Class Customer
                Public Property Name As String
            End Class

            Public Class Consumer
                Public Sub Run(customers As Customer())
                    Dim matches = From customer In customers Where customer.$$
                End Sub
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Name");
    }

    [Fact]
    public async Task XmlEmbeddedExpressionOffersMembersOfTheVisualBasicValue()
    {
        const string code = """
            Public Class Customer
                Public Property Name As String
            End Class

            Public Class Consumer
                Public Sub Run(customer As Customer)
                    Dim document = <customer><%= customer.$$ %></customer>
                End Sub
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Name");
    }

    [Fact]
    public async Task IncompleteFieldDeclarationStillOffersProjectTypes()
    {
        const string code = """
            Public Class Customer
            End Class

            Public Class Consumer
                Private pending As Cus$$
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Customer");
    }

    [Fact]
    public async Task ATypeInAnotherProjectFileContributesItsMembers()
    {
        const string code = """
            Public Class Consumer
                Public Sub Run(customer As ExternalCustomer)
                    Dim value = customer.$$
                End Sub
            End Class
            """;
        const string otherFile = """
            Public Class ExternalCustomer
                Public Property AccountNumber As String
            End Class
            """;

        var (items, _) = await CompleteAsync(code, additionalSource: otherFile);
        var documentPaths = _service!.CurrentSolution!.Projects
            .SelectMany(project => project.Documents)
            .Select(document => document.FilePath);

        Assert.Contains(Path.Combine(_root, "Other.vb"), documentPaths);
        Assert.Contains(items, item => item.DisplayText == "AccountNumber");
    }

    [Fact]
    public async Task EnumMemberCompletionOffersDeclaredValues()
    {
        const string code = """
            Public Enum PaintColor
                Gold
                Silver
            End Enum

            Public Class Canvas
                Private selected As PaintColor = PaintColor.$$
            End Class
            """;

        var (items, _) = await CompleteAsync(code);

        Assert.Contains(items, item => item.DisplayText == "Gold");
        Assert.Contains(items, item => item.DisplayText == "Silver");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ConditionalMembersFollowEvaluatedProjectConstants(bool enabled, bool importedProperties)
    {
        const string code = """
            Public Class FeatureTarget
            #If FEATURE Then
                Public Property ActiveMember As String
            #Else
                Public Property InactiveMember As String
            #End If
            End Class

            Public Class Consumer
                Public Sub Run(target As FeatureTarget)
                    Dim value = target.$$
                End Sub
            End Class
            """;
        var defineConstants = $"FEATURE={(enabled ? "True" : "False")}";
        var (items, _) = await CompleteAsync(code, defineConstants, importedProperties);
        var projectDocument = Assert.Single(
            _service!.CurrentSolution!.Projects.SelectMany(project => project.Documents),
            document => document.FilePath == Path.Combine(_root, "Program.vb"));
        var parseOptions = Assert.IsType<VisualBasicParseOptions>(projectDocument.Project.ParseOptions);
        var symbols = string.Join(", ", parseOptions.PreprocessorSymbols.Select(symbol => $"{symbol.Key}={symbol.Value}"));
        var warnings = string.Join(" | ", _service.LoadWarnings);
        Assert.True(
            parseOptions.PreprocessorSymbols.Any(symbol =>
                string.Equals(symbol.Key, "FEATURE", StringComparison.OrdinalIgnoreCase)
                && Equals(symbol.Value, enabled)),
            $"Expected FEATURE={enabled}; actual symbols: {symbols}; document: {projectDocument.FilePath}; warnings: {warnings}");

        var expected = enabled ? "ActiveMember" : "InactiveMember";
        var excluded = enabled ? "InactiveMember" : "ActiveMember";

        Assert.Contains(items, item => item.DisplayText == expected);
        Assert.DoesNotContain(items, item => item.DisplayText == excluded);
    }

    private async Task<(IReadOnlyList<CompletionItem> Items, string Source)> CompleteAsync(
        string markedSource, string? defineConstants = null, bool importedProperties = false,
        string? additionalSource = null)
    {
        var caret = markedSource.IndexOf("$$", StringComparison.Ordinal);
        Assert.True(caret >= 0);
        var source = markedSource.Remove(caret, 2);
        var projectPath = Path.Combine(_root, "Probe.vbproj");
        var sourcePath = Path.Combine(_root, "Program.vb");

        if (importedProperties)
        {
            var propertiesPath = Path.Combine(_root, "Directory.Build.props");
            await File.WriteAllTextAsync(propertiesPath, $$"""
                <Project>
                  <PropertyGroup>
                    <DefineConstants>{{defineConstants}}</DefineConstants>
                  </PropertyGroup>
                </Project>
                """);
        }

        var projectConstants = defineConstants is not null && !importedProperties
            ? $"<DefineConstants>{defineConstants}</DefineConstants>"
            : "";
        await File.WriteAllTextAsync(projectPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
                {{projectConstants}}
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(sourcePath, source);
        if (additionalSource is not null)
            await File.WriteAllTextAsync(Path.Combine(_root, "Other.vb"), additionalSource);

        _service = new RoslynLanguageService();
        await _service.OpenSolutionAsync(projectPath);
        var items = await _service.GetCompletionsAsync(sourcePath, caret, source);
        return (items, source);
    }

    private static async Task<string> CommitAsync(CompletionItem item, string source)
    {
        Assert.NotNull(item.ResolveCommit);
        var commit = await item.ResolveCommit(CancellationToken.None);
        Assert.NotNull(commit);
        return source[..commit.Start] + commit.Text + source[(commit.Start + commit.Length)..];
    }

    public void Dispose()
    {
        _service?.Dispose();
        ScratchFolder.Delete(_root);
    }
}
