using Basalt.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Tests;

public sealed class MetadataNavigationTests
{
    [Fact]
    public async Task RepeatedStandaloneNavigationReusesTheSameMetadataFile()
    {
        const string source = "Module Probe\nSub Main()\nSystem.Console.WriteLine(42)\nEnd Sub\nEnd Module";
        using var service = new RoslynLanguageService();
        var position = source.IndexOf("WriteLine", StringComparison.Ordinal);

        var first = await service.GoToDefinitionAsync("Probe.vb", position, source);
        var second = await service.GoToDefinitionAsync("Probe.vb", position, source);

        Assert.NotNull(first);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task ConcurrentNavigationDoesNotRewriteAPublishedMetadataFile()
    {
        const string source = "Module Probe\nSub Main()\nSystem.Console.WriteLine(42)\nEnd Sub\nEnd Module";
        using var service = new RoslynLanguageService();
        var position = source.IndexOf("WriteLine", StringComparison.Ordinal);
        var first = await service.GoToDefinitionAsync("Probe.vb", position, source);
        Assert.NotNull(first);
        var path = first.Value.FilePath;
        var original = await File.ReadAllTextAsync(path);
        var markerTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, markerTime);

        using var openReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var requests = Enumerable.Range(0, 4)
            .Select(_ => service.GoToDefinitionAsync("Probe.vb", position, source));
        var targets = await Task.WhenAll(requests);

        Assert.All(targets, target => Assert.Equal(first, target));
        Assert.Equal(markerTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task AProjectRootNamespaceDoesNotChangeTheMetadataDeclarationIdentity()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-rooted-metadata-");
        try
        {
            var project = Path.Combine(directory.FullName, "Probe.vbproj");
            var file = Path.Combine(directory.FullName, "Probe.vb");
            const string source = "Module Probe\nSub Main()\nSystem.Console.WriteLine(42)\nEnd Sub\nEnd Module";
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <RootNamespace>Example.Application</RootNamespace>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(file, source);
            using var service = new RoslynLanguageService();
            await service.OpenSolutionAsync(project);

            var target = await service.GoToDefinitionAsync(file, source.IndexOf("WriteLine", StringComparison.Ordinal));

            Assert.NotNull(target);
            Assert.Contains("Namespace Global.System", await File.ReadAllTextAsync(target.Value.FilePath), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("\"sample\"", "String")]
    [InlineData("42", "Int32")]
    public async Task FrameworkMethodNavigationResolvesTheSelectedOverload(string argument, string parameterType)
    {
        var source = $"Module Probe\nSub Main()\nSystem.Console.WriteLine({argument})\nEnd Sub\nEnd Module";
        using var service = new RoslynLanguageService();

        var target = await service.GoToDefinitionAsync(
            "Probe.vb", source.IndexOf("WriteLine", StringComparison.Ordinal), source);

        Assert.NotNull(target);
        var (path, line, column) = target.Value;
        var text = await File.ReadAllTextAsync(path);
        var tree = VisualBasicSyntaxTree.ParseText(text);
        var position = tree.GetText().Lines[line - 1].Start + column - 1;
        var token = (await tree.GetRootAsync()).FindToken(position);
        Assert.Equal("WriteLine", token.ValueText);

        var declaration = token.Parent!.AncestorsAndSelf().OfType<MethodStatementSyntax>().First();
        Assert.Contains(parameterType, declaration.ParameterList!.ToString(), StringComparison.Ordinal);
        Assert.Contains("System.Console", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("System.Text.StringBuilder", "StringBuilder")]
    [InlineData("System.Collections.Generic.List(Of String)", "List")]
    public async Task FrameworkTypeNavigationResolvesItsDeclaration(string typeName, string identifier)
    {
        var source = $"Module Probe\nDim Value As {typeName}\nEnd Module";
        using var service = new RoslynLanguageService();

        var target = await service.GoToDefinitionAsync(
            "Probe.vb", source.IndexOf(identifier, StringComparison.Ordinal), source);

        Assert.NotNull(target);
        var (path, line, column) = target.Value;
        var tree = VisualBasicSyntaxTree.ParseText(await File.ReadAllTextAsync(path));
        var position = tree.GetText().Lines[line - 1].Start + column - 1;
        var token = (await tree.GetRootAsync()).FindToken(position);

        Assert.Equal(identifier, token.ValueText);
        Assert.IsType<ClassStatementSyntax>(token.Parent);
    }

    [Theory]
    [InlineData("\"sample\".Length", "Length")]
    [InlineData("System.Environment.SpecialFolder.ApplicationData", "ApplicationData")]
    public async Task FrameworkMemberNavigationResolvesTheDeclaration(string expression, string identifier)
    {
        var source = $"Module Probe\nSub Main()\nDim Value = {expression}\nEnd Sub\nEnd Module";
        using var service = new RoslynLanguageService();

        var target = await service.GoToDefinitionAsync(
            "Probe.vb", source.IndexOf(identifier, StringComparison.Ordinal), source);

        Assert.NotNull(target);
        var (path, line, column) = target.Value;
        var tree = VisualBasicSyntaxTree.ParseText(await File.ReadAllTextAsync(path));
        var position = tree.GetText().Lines[line - 1].Start + column - 1;

        Assert.Equal(identifier, (await tree.GetRootAsync()).FindToken(position).ValueText);
        Assert.True(service.IsMetadataSource(path));
        Assert.Empty(await service.GetQuickActionsAsync(path, "MessageBox", 0));
    }
}
