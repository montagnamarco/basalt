using System.Net.Http;
using System.Text.Json;

namespace Basalt.Workspace;

/// <summary>A package returned by a NuGet search source.</summary>
public sealed record NuGetPackageSearchResult(string Id, string Version, string? Description, string? Authors);

/// <summary>A page of package search results and the offset of the next page, if available.</summary>
public sealed record NuGetPackageSearchPage(IReadOnlyList<NuGetPackageSearchResult> Results, int? NextSkip);

/// <summary>Searches a NuGet V3 source and lists a package's versions.</summary>
public interface INuGetPackageCatalog : IDisposable
{
    Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(
        string query, bool includePrerelease, CancellationToken cancellationToken = default);

    async Task<NuGetPackageSearchPage> SearchPageAsync(
        string query, bool includePrerelease, int skip, int take, CancellationToken cancellationToken = default)
    {
        if (skip != 0)
            return new NuGetPackageSearchPage([], null);

        var results = await SearchAsync(query, includePrerelease, cancellationToken);
        return new NuGetPackageSearchPage(results, null);
    }

    Task<IReadOnlyList<string>> GetVersionsAsync(
        string packageId, bool includePrerelease, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads NuGet V3 search and flat-container resources discovered from a source's service index.
/// </summary>
public sealed class NuGetPackageCatalog : INuGetPackageCatalog
{
    private static readonly Uri DefaultServiceIndex = new("https://api.nuget.org/v3/index.json");
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Uri _serviceIndex;
    private readonly SemaphoreSlim _resourceLock = new(1, 1);
    private Uri? _searchEndpoint;
    private Uri? _packageBaseAddress;
    private bool _disposed;

    /// <summary>Creates a catalog for nuget.org.</summary>
    public NuGetPackageCatalog()
        : this(new HttpClient(), DefaultServiceIndex, ownsHttpClient: true)
    {
    }

    /// <summary>Creates a catalog for the specified V3 package source.</summary>
    public NuGetPackageCatalog(Uri serviceIndex)
        : this(new HttpClient(), serviceIndex, ownsHttpClient: true)
    {
    }

    /// <summary>Creates a catalog for tests or another V3 package source.</summary>
    public NuGetPackageCatalog(HttpClient httpClient, Uri serviceIndex)
        : this(httpClient, serviceIndex, ownsHttpClient: false)
    {
    }

    private NuGetPackageCatalog(HttpClient httpClient, Uri serviceIndex, bool ownsHttpClient)
    {
        _httpClient = httpClient;
        _serviceIndex = serviceIndex;
        _ownsHttpClient = ownsHttpClient;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(
        string query, bool includePrerelease, CancellationToken cancellationToken = default)
    {
        var page = await SearchPageAsync(query, includePrerelease, 0, 50, cancellationToken);
        return page.Results;
    }

    /// <inheritdoc />
    public async Task<NuGetPackageSearchPage> SearchPageAsync(
        string query, bool includePrerelease, int skip, int take, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        var searchEndpoint = await GetSearchEndpointAsync(cancellationToken);
        var encodedQuery = Uri.EscapeDataString(query.Trim());
        var prerelease = includePrerelease ? "true" : "false";
        var separator = searchEndpoint.Query.Length == 0 ? "?" : "&";
        var requestUri = new Uri(
            $"{searchEndpoint}{separator}q={encodedQuery}&skip={skip}&take={take}&prerelease={prerelease}&semVerLevel=2.0.0");
        using var response = await _httpClient.GetAsync(requestUri, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var packages))
            return new NuGetPackageSearchPage([], null);

        var packageCount = packages.GetArrayLength();
        var results = packages.EnumerateArray()
            .Select(ReadSearchResult)
            .Where(package => package is not null)
            .Select(package => package!)
            .ToArray();

        var nextOffset = checked(skip + packageCount);
        var hasTotal = document.RootElement.TryGetProperty("totalHits", out var totalProperty)
            && totalProperty.TryGetInt64(out var totalHits)
            && totalHits >= 0;
        var hasMore = packageCount > 0 && (hasTotal ? totalProperty.GetInt64() > nextOffset : packageCount == take);
        return new NuGetPackageSearchPage(results, hasMore ? nextOffset : null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetVersionsAsync(
        string packageId, bool includePrerelease, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var packageBaseAddress = await GetPackageBaseAddressAsync(cancellationToken);
        var normalizedBase = packageBaseAddress.AbsoluteUri.EndsWith('/')
            ? packageBaseAddress
            : new Uri(packageBaseAddress.AbsoluteUri + "/");
        var requestUri = new Uri(normalizedBase, $"{Uri.EscapeDataString(packageId.ToLowerInvariant())}/index.json");
        using var response = await _httpClient.GetAsync(requestUri, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("versions", out var versions))
            return [];

        return versions.EnumerateArray()
            .Select(version => version.GetString())
            .Where(version => version is not null)
            .Select(version => version!)
            .Where(version => includePrerelease || !version.Contains('-', StringComparison.Ordinal))
            .Reverse()
            .ToArray();
    }

    private async Task<Uri> GetSearchEndpointAsync(CancellationToken cancellationToken)
    {
        await EnsureResourcesAsync(cancellationToken);
        return _searchEndpoint!;
    }

    private async Task<Uri> GetPackageBaseAddressAsync(CancellationToken cancellationToken)
    {
        await EnsureResourcesAsync(cancellationToken);
        return _packageBaseAddress!;
    }

    private async Task EnsureResourcesAsync(CancellationToken cancellationToken)
    {
        if (_searchEndpoint is not null && _packageBaseAddress is not null)
            return;

        await _resourceLock.WaitAsync(cancellationToken);
        try
        {
            if (_searchEndpoint is not null && _packageBaseAddress is not null)
                return;

            using var response = await _httpClient.GetAsync(_serviceIndex, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);
            var resources = document.RootElement.GetProperty("resources").EnumerateArray();
            foreach (var resource in resources)
            {
                if (!resource.TryGetProperty("@id", out var idProperty)
                    || !Uri.TryCreate(idProperty.GetString(), UriKind.Absolute, out var resourceUri)
                    || (_serviceIndex.Scheme == Uri.UriSchemeHttps
                        && (resourceUri.Scheme != Uri.UriSchemeHttps || resourceUri.UserInfo.Length != 0))
                    || !resource.TryGetProperty("@type", out var typeProperty))
                    continue;

                var resourceType = typeProperty.ValueKind == JsonValueKind.Array
                    ? typeProperty.EnumerateArray().Select(item => item.GetString()).FirstOrDefault(IsSupportedResourceType)
                    : typeProperty.GetString();

                if (resourceType?.StartsWith("SearchQueryService", StringComparison.OrdinalIgnoreCase) == true)
                    _searchEndpoint ??= resourceUri;

                if (resourceType?.StartsWith("PackageBaseAddress", StringComparison.OrdinalIgnoreCase) == true)
                    _packageBaseAddress ??= resourceUri;
            }

            if (_searchEndpoint is null || _packageBaseAddress is null)
                throw new InvalidDataException("The NuGet service index does not expose search and package content resources.");
        }
        finally
        {
            _resourceLock.Release();
        }
    }

    private static bool IsSupportedResourceType(string? resourceType) =>
        resourceType?.StartsWith("SearchQueryService", StringComparison.OrdinalIgnoreCase) == true
        || resourceType?.StartsWith("PackageBaseAddress", StringComparison.OrdinalIgnoreCase) == true;

    private static NuGetPackageSearchResult? ReadSearchResult(JsonElement package)
    {
        if (!package.TryGetProperty("id", out var idProperty)
            || !package.TryGetProperty("version", out var versionProperty))
            return null;

        var id = idProperty.GetString();
        var version = versionProperty.GetString();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
            return null;

        return new NuGetPackageSearchResult(
            id,
            version,
            GetOptionalString(package, "description"),
            GetAuthors(package));
    }

    private static string? GetOptionalString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? GetAuthors(JsonElement package)
    {
        if (!package.TryGetProperty("authors", out var authors))
            return null;

        if (authors.ValueKind == JsonValueKind.String)
            return authors.GetString();

        if (authors.ValueKind != JsonValueKind.Array)
            return null;

        return string.Join(", ", authors.EnumerateArray()
            .Select(author => author.GetString())
            .Where(author => !string.IsNullOrWhiteSpace(author)));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
