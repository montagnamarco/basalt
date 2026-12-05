using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class PortableFormsReferenceTests
{
    [Theory]
    [InlineData(false, "net11.0", "net11.0", true)]
    [InlineData(true, "net11.0", "net11.0", true)]
    [InlineData(true, "net10.0", "net11.0", false)]
    [InlineData(true, "net10.0", "net10.0", true)]
    public void FallbackSelectsAnOutputOfTheRequestedFramework(
        bool artifactsLayout, string availableFramework, string requestedFramework, bool shouldResolve)
    {
        var directory = Directory.CreateTempSubdirectory("basalt-portable-forms-reference-");
        try
        {
            const string assemblyName = "System.Windows.Forms.dll";
            var projectPath = Path.Combine(directory.FullName, "Basalt.Forms.csproj");
            var outputRoot = Path.Combine(directory.FullName, "bin", "winforms-net11");
            var buildDirectory = artifactsLayout
                ? Path.Combine(outputRoot, $"debug_{availableFramework}")
                : Path.Combine(outputRoot, "Debug", availableFramework);
            Directory.CreateDirectory(buildDirectory);
            var availableOutput = Path.Combine(buildDirectory, assemblyName);
            File.WriteAllBytes(availableOutput, []);

            var requestedOutput = Path.Combine(outputRoot, "Release", requestedFramework, assemblyName);
            var resolved = RoslynLanguageService.FindPortableFormsReference(projectPath, requestedOutput, requestedFramework);

            Assert.Equal(shouldResolve ? availableOutput : null, resolved);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FallbackFindsDebugBesideAnUnavailableReleaseArtifactsOutput()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-portable-forms-artifacts-");
        try
        {
            var projectPath = Path.Combine(directory.FullName, "Basalt.Forms.csproj");
            var artifactsRoot = Path.Combine(directory.FullName, "artifacts", "bin", "Basalt.Forms");
            var debugDirectory = Directory.CreateDirectory(Path.Combine(artifactsRoot, "debug_net11.0"));
            const string assemblyName = "System.Windows.Forms.dll";
            var debugOutput = Path.Combine(debugDirectory.FullName, assemblyName);
            File.WriteAllBytes(debugOutput, []);

            var releaseOutput = Path.Combine(artifactsRoot, "release_net11.0", assemblyName);
            var resolved = RoslynLanguageService.FindPortableFormsReference(projectPath, releaseOutput, "net11.0");

            Assert.Equal(debugOutput, resolved);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
