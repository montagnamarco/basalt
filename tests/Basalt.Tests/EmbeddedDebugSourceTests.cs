using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class EmbeddedDebugSourceTests
{
    [Theory]
    [InlineData("portable")]
    [InlineData("embedded")]
    public async Task RecoversCompilerEmbeddedSourceAfterTheFileIsRemoved(string debugType)
    {
        var root = NetCoreDebugService.ResolvePath(
            Directory.CreateTempSubdirectory("basalt-embedded-source-").FullName);
        try
        {
            var project = NetCoreDebugTargets.ExeProject.Replace("<DebugType>portable</DebugType>", $"""
                <DebugType>{debugType}</DebugType>
                <EmbedAllSources>true</EmbedAllSources>
                """, StringComparison.Ordinal);
            var sourceText = """
                Module Program
                    Sub Main()
                        Console.WriteLine("Embedded source")
                    End Sub
                End Module
                """;
            var (_, sourcePath, assemblyPath) = await NetCoreDebugTargets.BuildAsync(
                root, "Probe", sourceText, project, $"net{Environment.Version.Major}.0");
            var original = await File.ReadAllBytesAsync(sourcePath);
            File.Delete(sourcePath);

            Assert.Equal(original, EmbeddedDebugSource.Read(assemblyPath, sourcePath));
            Assert.Null(EmbeddedDebugSource.Read(assemblyPath, Path.Combine(root, "Missing.vb")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
