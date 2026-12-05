using System.Text.Json;
using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class SourceLinkDocumentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsCompilerDocumentUrlAndValidatesSourceBytes(bool exactMapping)
    {
        var root = NetCoreDebugService.ResolvePath(
            Directory.CreateTempSubdirectory("basalt source link ").FullName);
        try
        {
            var sourcePath = Path.Combine(root, "Program.vb");
            var wildcardPrefix = Path.GetDirectoryName(root) + Path.DirectorySeparatorChar;
            var mappings = new Dictionary<string, string>
            {
                [wildcardPrefix + "*"] = "https://example.test/commit/*"
            };
            if (exactMapping)
                mappings[sourcePath] = "https://example.test/exact/Program.vb";

            await File.WriteAllTextAsync(Path.Combine(root, "source.json"),
                JsonSerializer.Serialize(new { documents = mappings }));
            var project = NetCoreDebugTargets.ExeProject.Replace("</PropertyGroup>", """
                <EnableSourceLink>false</EnableSourceLink>
                <SourceLink>source.json</SourceLink>
                </PropertyGroup>
                """, StringComparison.Ordinal);
            const string text = "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n";
            var (_, _, assemblyPath) = await NetCoreDebugTargets.BuildAsync(
                root, "Probe", text, project, $"net{Environment.Version.Major}.0");

            var document = Assert.IsType<SourceLinkDocument>(SourceLinkDocument.Read(assemblyPath, sourcePath));
            var expectedUrl = exactMapping ? "https://example.test/exact/Program.vb"
                : $"https://example.test/commit/{Uri.EscapeDataString(Path.GetFileName(root))}/Program.vb";

            Assert.Equal(expectedUrl, document.Url.AbsoluteUri);
            Assert.True(document.Matches(await File.ReadAllBytesAsync(sourcePath)));
            Assert.False(document.Matches("modified"u8));

            var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
            using var matching = new HttpClient(new SourceResponse(sourceBytes, document.Url));
            Assert.Equal(text, await SourceLinkDownload.FetchAsync(document, CancellationToken.None, matching));

            using var edited = new HttpClient(new SourceResponse("modified"u8.ToArray(), document.Url));
            Assert.Null(await SourceLinkDownload.FetchAsync(document, CancellationToken.None, edited));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class SourceResponse(byte[] content, Uri expectedUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(expectedUrl, request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content)
            });
        }
    }
}
