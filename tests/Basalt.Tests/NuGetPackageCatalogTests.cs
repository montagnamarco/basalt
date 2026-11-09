using System.Net;
using System.Text;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class NuGetPackageCatalogTests
{
    private static readonly Uri ServiceIndex = new("https://packages.test/v3/index.json");

    [Fact]
    public async Task SearchDiscoversTheEndpointAndPassesPrereleaseAndSemVerOptions()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v3/index.json" => Json("""
                {
                  "resources": [
                    { "@id": "https://packages.test/query", "@type": ["SearchQueryService/3.5.0", "SearchQueryService"] },
                    { "@id": "https://packages.test/flat/", "@type": "PackageBaseAddress/3.0.0" }
                  ]
                }
                """),
            "/query" => Json("""
                {
                  "data": [
                    {
                      "id": "Humanizer",
                      "version": "3.0.0-beta.1",
                      "description": "Human readable strings",
                      "authors": ["One", "Two"]
                    }
                  ]
                }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var httpClient = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(httpClient, ServiceIndex);

        var result = Assert.Single(await catalog.SearchAsync("human readable", includePrerelease: true));

        Assert.Equal("Humanizer", result.Id);
        Assert.Equal("3.0.0-beta.1", result.Version);
        Assert.Equal("Human readable strings", result.Description);
        Assert.Equal("One, Two", result.Authors);
        var query = handler.Requests.Single(request => request.AbsolutePath == "/query").Query;
        Assert.Contains("q=human%20readable", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prerelease=true", query, StringComparison.Ordinal);
        Assert.Contains("semVerLevel=2.0.0", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchPagesPassOffsetsAndAdvanceByTheServerPageSize()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v3/index.json" => Json("""
                { "resources": [
                  { "@id": "https://packages.test/query?source=custom", "@type": "SearchQueryService/3.0.0" },
                  { "@id": "https://packages.test/flat/", "@type": "PackageBaseAddress/3.0.0" }
                ] }
                """),
            "/query" => Json("""
                { "totalHits": 53, "data": [
                  { "id": "Package.One", "version": "1.0.0" },
                  { "id": "Invalid.Without.Version" }
                ] }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var httpClient = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(httpClient, ServiceIndex);

        var page = await catalog.SearchPageAsync("test query", false, 50, 2);

        Assert.Single(page.Results);
        Assert.Equal(52, page.NextSkip);
        var query = handler.Requests.Single(request => request.AbsolutePath == "/query").Query;
        Assert.Contains("source=custom", query, StringComparison.Ordinal);
        Assert.Contains("q=test%20query", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skip=50", query, StringComparison.Ordinal);
        Assert.Contains("take=2", query, StringComparison.Ordinal);
        Assert.Contains("prerelease=false", query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ \"totalHits\": 52, \"data\": [{ \"id\": \"A\", \"version\": \"1.0\" }, { \"id\": \"B\", \"version\": \"1.0\" }] }", false)]
    [InlineData("{ \"data\": [{ \"id\": \"A\", \"version\": \"1.0\" }, { \"id\": \"B\", \"version\": \"1.0\" }] }", true)]
    [InlineData("{ \"data\": [{ \"id\": \"A\", \"version\": \"1.0\" }] }", false)]
    public async Task SearchUsesTotalHitsOrPageLengthToFindTheEnd(string searchJson, bool hasNextPage)
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v3/index.json" => Json("""
                { "resources": [
                  { "@id": "https://packages.test/query", "@type": "SearchQueryService/3.0.0" },
                  { "@id": "https://packages.test/flat/", "@type": "PackageBaseAddress/3.0.0" }
                ] }
                """),
            "/query" => Json(searchJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var httpClient = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(httpClient, ServiceIndex);

        var page = await catalog.SearchPageAsync("package", false, 50, 2);

        Assert.Equal(hasNextPage, page.NextSkip.HasValue);
    }

    [Fact]
    public async Task VersionsAreNewestFirstAndExcludePrereleasesWhenRequested()
    {
        var handler = CreateHandler("""
            { "versions": ["1.0.0", "1.1.0-beta.1", "1.1.0", "2.0.0-alpha.1"] }
            """);
        using var httpClient = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(httpClient, ServiceIndex);

        var stableVersions = await catalog.GetVersionsAsync("Humanizer", includePrerelease: false);
        var allVersions = await catalog.GetVersionsAsync("Humanizer", includePrerelease: true);

        Assert.Equal(["1.1.0", "1.0.0"], stableVersions);
        Assert.Equal(["2.0.0-alpha.1", "1.1.0", "1.1.0-beta.1", "1.0.0"], allVersions);
        Assert.Contains(handler.Requests, request => request.AbsolutePath == "/flat/humanizer/index.json");
    }

    [Fact]
    public async Task SearchPropagatesCancellationToTheHttpRequest()
    {
        using var requestStarted = new ManualResetEventSlim();
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v3/index.json")
                return Json("""
                    {
                      "resources": [
                        { "@id": "https://packages.test/query", "@type": "SearchQueryService/3.0.0" },
                        { "@id": "https://packages.test/flat/", "@type": "PackageBaseAddress/3.0.0" }
                      ]
                    }
                    """);

            requestStarted.Set();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingStream())
            };
        });
        using var httpClient = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(httpClient, ServiceIndex);
        using var cancellation = new CancellationTokenSource();

        var search = catalog.SearchAsync("abc", includePrerelease: false, cancellation.Token);
        Assert.True(requestStarted.Wait(TimeSpan.FromSeconds(2)));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
    }

    [Fact]
    public async Task IndependentConfiguredIndexesRouteSearchPagesAndVersionsToTheirOwnResources()
    {
        var handler = new RecordingHandler(request =>
        {
            var source = request.RequestUri!.Host;
            return request.RequestUri.AbsolutePath switch
            {
                "/index" => Json($$"""
                    { "resources": [
                      { "@id": "https://{{source}}/query", "@type": "SearchQueryService/3.0.0" },
                      { "@id": "https://{{source}}/flat/", "@type": "PackageBaseAddress/3.0.0" }
                    ] }
                    """),
                "/query" => Json("{ \"totalHits\": 0, \"data\": [] }"),
                "/flat/package/index.json" => Json("{ \"versions\": [\"1.0.0\"] }"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        using var client = new HttpClient(handler);
        using var first = new NuGetPackageCatalog(client, new Uri("https://first.invalid/index"));
        using var second = new NuGetPackageCatalog(client, new Uri("https://second.invalid/index"));
        await first.SearchPageAsync("package", false, 50, 10);
        await second.SearchPageAsync("package", false, 50, 10);
        await first.GetVersionsAsync("package", false);
        await second.GetVersionsAsync("package", false);
        foreach (var host in new[] { "first.invalid", "second.invalid" })
        {
            Assert.Contains(handler.Requests, uri => uri.Host == host && uri.AbsolutePath == "/index");
            Assert.Contains(handler.Requests, uri => uri.Host == host && uri.AbsolutePath == "/query" && uri.Query.Contains("skip=50"));
            Assert.Contains(handler.Requests, uri => uri.Host == host && uri.AbsolutePath == "/flat/package/index.json");
        }
    }

    [Theory]
    [InlineData("http://packages.test/query", "https://packages.test/flat/")]
    [InlineData("https://user:secret@packages.test/query", "https://packages.test/flat/")]
    [InlineData("https://packages.test/query", "http://packages.test/flat/")]
    [InlineData("https://packages.test/query", "https://user:secret@packages.test/flat/")]
    public async Task HttpsIndexCannotAdvertiseInsecureOrCredentialBearingResources(string search, string content)
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath == "/v3/index.json"
            ? Json($$"""
                { "resources": [
                  { "@id": "{{search}}", "@type": "SearchQueryService/3.0.0" },
                  { "@id": "{{content}}", "@type": "PackageBaseAddress/3.0.0" }
                ] }
                """)
            : Json("{ \"data\": [], \"versions\": [] }"));
        using var client = new HttpClient(handler);
        using var catalog = new NuGetPackageCatalog(client, ServiceIndex);

        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.SearchAsync("example", false));
        Assert.Single(handler.Requests);
        Assert.Equal(ServiceIndex, handler.Requests[0]);
    }

    private static RecordingHandler CreateHandler(string versionsJson) => new(request => request.RequestUri!.AbsolutePath switch
    {
        "/v3/index.json" => Json("""
            {
              "resources": [
                { "@id": "https://packages.test/query", "@type": "SearchQueryService/3.0.0" },
                { "@id": "https://packages.test/flat/", "@type": "PackageBaseAddress/3.0.0" }
              ]
            }
            """),
        "/flat/humanizer/index.json" => Json(versionsJson),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound)
    });

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class BlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
