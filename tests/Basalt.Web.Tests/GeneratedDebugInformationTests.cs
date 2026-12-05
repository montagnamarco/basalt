using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Basalt.Web.Tests;

/// <summary>
/// The debugging information a real build leaves for a Visual Basic template.
/// </summary>
/// <remarks>
/// Read from the sample's own PDB, produced by the generator inside an
/// ordinary dotnet build: a writer can be right in isolation and the build
/// still call it without a file path, which is how components used to reach
/// the compiler with no #ExternalSource at all and no breakpoint in a
/// .vbrazor could bind.
/// </remarks>
public sealed class GeneratedDebugInformationTests
{
    private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");

    // The sample sources stay in the checkout when MSBuild writes artifacts elsewhere.
    private static string SampleFolder => Path.GetFullPath(
        typeof(GeneratedDebugInformationTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SampleProjectDirectory").Value!);

    /// <summary>Every document the PDB names, with its checksum.</summary>
    private static Dictionary<string, (Guid Algorithm, byte[] Hash)> Documents()
    {
        var assembly = typeof(Basalt.Sample.Mvc.Program).Assembly.Location;
        var pdb = Path.ChangeExtension(assembly, ".pdb");

        using var stream = File.OpenRead(pdb);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();

        return reader.Documents
            .Select(reader.GetDocument)
            .ToDictionary(
                d => Path.GetFullPath(reader.GetString(d.Name)),
                d => (reader.GetGuid(d.HashAlgorithm), reader.GetBlobBytes(d.Hash)),
                StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Views", "Home", "Index.vbhtml")]
    [InlineData("Components", "Tally.vbrazor")]
    public void TheTemplateIsInThePdbWithTheChecksumOfTheFileOnDisk(params string[] relative)
    {
        var path = Path.GetFullPath(Path.Combine([SampleFolder, .. relative]));

        var documents = Documents();

        Assert.True(documents.ContainsKey(path),
            $"{path} is not a document of the PDB; it has:\n{string.Join("\n", documents.Keys)}");

        // Of the bytes on disk, BOM and line endings included: a checksum of
        // the decoded text would disagree with the file and a debugger would
        // refuse it, which is worse than having no checksum at all.
        var (algorithm, hash) = documents[path];

        Assert.Equal(Sha256, algorithm);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(path)), hash);
    }

    [Theory]
    [InlineData("Clicker.vbrazor", "Sub() count += 1", "_Lambda$__")]
    [InlineData("Clicker.vbrazor", "AddressOf ShoutAsync", "BuildRenderTree")]
    [InlineData("Tally.vbrazor", "Sub(args) count += args.Amount", "_Lambda$__")]
    public void TheComponentEventAttributeHasAVisibleSequencePoint(string component, string handler, string methodNamePrefix)
    {
        var path = Path.Combine(SampleFolder, "Components", component);
        var lines = File.ReadAllLines(path);
        var line = Array.FindIndex(lines, text => text.Contains(handler, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"The handler '{handler}' is missing from {path}.");

        var assembly = typeof(Basalt.Sample.Mvc.Program).Assembly.Location;
        using var image = new PEReader(File.OpenRead(assembly));
        var assemblyMetadata = image.GetMetadataReader();
        var pdb = Path.ChangeExtension(assembly, ".pdb");
        using var stream = File.OpenRead(pdb);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();

        var points = reader.MethodDebugInformation
            .Where(handle =>
            {
                var method = assemblyMetadata.GetMethodDefinition(
                    MetadataTokens.MethodDefinitionHandle(MetadataTokens.GetRowNumber(handle)));
                return assemblyMetadata.GetString(method.Name).StartsWith(methodNamePrefix, StringComparison.Ordinal);
            })
            .SelectMany(handle => reader.GetMethodDebugInformation(handle).GetSequencePoints())
            .Where(point => !point.IsHidden && !point.Document.IsNil);
        Assert.Contains(points, point => point.StartLine == line
            && string.Equals(Path.GetFullPath(reader.GetString(reader.GetDocument(point.Document).Name)), path,
                StringComparison.OrdinalIgnoreCase));
    }
}
