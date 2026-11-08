using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;

namespace Basalt.Tests;

[Collection("PackageBuild")]
public sealed class PackageDocumentationTests
{
    [Fact]
    public async Task EveryLibraryPackageIncludesItsReadmeLicenseAndMetadata()
    {
        var repository = FindRepository();
        Assert.SkipWhen(repository is null, "The repository root was not found.");

        var output = Directory.CreateTempSubdirectory("basalt-package-documentation-").FullName;
        try
        {
            await PackLibrariesAsync(repository!, output);
            var packages = Directory.GetFiles(output, "*.nupkg");
            Assert.Equal(6, packages.Length);
            var license = await File.ReadAllTextAsync(Path.Combine(repository!, "LICENSE"));

            foreach (var package in packages)
                AssertDocumentation(package, license);
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    private static string? FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Basalt.slnx")))
            directory = directory.Parent;

        return directory?.FullName;
    }

    private static async Task PackLibrariesAsync(string repository, string output)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        var arguments = new[]
        {
            "msbuild", "build/Packages.proj", "-t:NuGet",
            $"-p:PackageRoot={output}", "-nologo", "-m:1", "-nr:false",
            "-p:UseSharedCompilation=false"
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            var finished = Task.WhenAll(process.WaitForExitAsync(), standardOutput, standardError);
            await finished.WaitAsync(TimeSpan.FromMinutes(5));
            var capturedOutput = await standardOutput;
            var capturedError = await standardError;
            Assert.True(process.ExitCode == 0, capturedOutput + capturedError);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static void AssertDocumentation(string package, string expectedLicense)
    {
        using var archive = ZipFile.OpenRead(package);
        Assert.False(string.IsNullOrWhiteSpace(ReadEntry(archive, "README.md")), package);
        Assert.Equal(expectedLicense, ReadEntry(archive, "LICENSE"));

        var manifests = archive.Entries
            .Where(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
        var manifest = Assert.Single(manifests);
        var document = XDocument.Parse(ReadEntry(archive, manifest.FullName));
        var packageNamespace = document.Root!.Name.Namespace;
        var metadata = document.Root.Element(packageNamespace + "metadata")!;
        Assert.Equal("README.md", metadata.Element(packageNamespace + "readme")?.Value);
        var license = metadata.Element(packageNamespace + "license");
        Assert.Equal("expression", license?.Attribute("type")?.Value);
        Assert.Equal("MIT", license?.Value);

        var dependencies = metadata.Descendants(packageNamespace + "dependency");
        Assert.DoesNotContain(dependencies, dependency =>
            dependency.Attribute("id")?.Value is "Basalt.Shell" or "Basalt.Workspace" or "Basalt.Designer" or "Basalt.Core");
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }
}
