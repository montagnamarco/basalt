using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Basalt.Workspace.Ai.Install;

/// <summary>
/// Fetches from GitHub and from nowhere else.
///
/// Redirects are followed by hand, one hop at a time, because the automatic
/// follower accepts any host: a release asset really does redirect (to a
/// <c>githubusercontent.com</c> storage host), so the rule is that every hop
/// must be HTTPS and on a GitHub host, and a hop that is not ends the download.
/// </summary>
internal sealed class GitHubDownloader(HttpClient http)
{
    private const int MaximumRedirects = 5;

    /// <summary>How long a transfer may make no progress before it is given up.</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A client that never follows redirects itself and keeps no cookies.
    /// </summary>
    public static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Basalt-IDE", "1.0"));

        return client;
    }

    /// <summary>
    /// Whether a URL may be fetched: HTTPS, on github.com or one of its
    /// subdomains, or on a <c>githubusercontent.com</c> host.
    /// </summary>
    public static bool IsAllowed(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps
        && url.IsDefaultPort
        && url.UserInfo.Length == 0
        && IsGitHubHost(url.Host);

    private static bool IsGitHubHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("githubusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>A small text document (release JSON, checksum list), bounded in size.</summary>
    public async Task<string> GetTextAsync(Uri url, string accept, long maximumBytes, CancellationToken ct)
    {
        using var response = await OpenAsync(url, accept, ct).ConfigureAwait(false);

        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new ComponentInstallException(ComponentInstallError.TooLarge, url.ToString());

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();

        await CopyBoundedAsync(stream, buffer, maximumBytes, null, null, ct).ConfigureAwait(false);

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>
    /// Streams a file to disk, hashing it as it goes, never reading past
    /// <paramref name="maximumBytes"/>.
    /// </summary>
    public async Task<string> DownloadAsync(
        Uri url,
        string destinationPath,
        long expectedBytes,
        long maximumBytes,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        using var response = await OpenAsync(url, "application/octet-stream", ct).ConfigureAwait(false);

        // The release said how large the file is: a server that claims more is not sending that file.
        var declared = response.Content.Headers.ContentLength;

        if (declared > maximumBytes || (declared is { } length && expectedBytes > 0 && length != expectedBytes))
            throw new ComponentInstallException(ComponentInstallError.TooLarge, url.ToString());

        var limit = expectedBytes > 0 ? Math.Min(expectedBytes, maximumBytes) : maximumBytes;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = new FileStream(
            destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var written = await CopyBoundedAsync(stream, file, limit, hash, progress, ct, StallTimeout)
            .ConfigureAwait(false);

        if (expectedBytes > 0 && written != expectedBytes)
            throw new ComponentInstallException(
                ComponentInstallError.Network, $"Received {written} of {expectedBytes} bytes.");

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri url, string accept, CancellationToken ct)
    {
        var current = url;

        for (var hop = 0; hop <= MaximumRedirects; hop++)
        {
            if (!IsAllowed(current))
                throw new ComponentInstallException(ComponentInstallError.UnsafeRedirect, current.ToString());

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));

            HttpResponseMessage response;

            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new ComponentInstallException(ComponentInstallError.Network, ex.Message, ex);
            }

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var target = response.Headers.Location;
                response.Dispose();

                if (target is null)
                    throw new ComponentInstallException(ComponentInstallError.UnsafeRedirect, current.ToString());

                current = target.IsAbsoluteUri ? target : new Uri(current, target);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();

                throw new ComponentInstallException(ComponentInstallError.Network, $"HTTP {status} from {current.Host}");
            }

            return response;
        }

        throw new ComponentInstallException(ComponentInstallError.UnsafeRedirect, "Too many redirects.");
    }

    /// <summary>
    /// Copies at most <paramref name="limit"/> bytes. A stream with one more
    /// byte than that is refused rather than truncated: truncating would give
    /// a file that merely fails its digest later, and keep reading all the while.
    /// </summary>
    private static async Task<long> CopyBoundedAsync(
        Stream source,
        Stream destination,
        long limit,
        IncrementalHash? hash,
        IProgress<long>? progress,
        CancellationToken ct,
        TimeSpan? stallTimeout = null)
    {
        var buffer = new byte[81920];
        long total = 0;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);

        while (true)
        {
            if (stallTimeout is { } timeout) stall.CancelAfter(timeout);

            int read;

            try
            {
                read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ComponentInstallException(ComponentInstallError.Network, "The transfer stalled.");
            }
            catch (IOException ex)
            {
                throw new ComponentInstallException(ComponentInstallError.Network, ex.Message, ex);
            }

            if (read == 0) return total;

            total += read;

            if (total > limit)
                throw new ComponentInstallException(ComponentInstallError.TooLarge, $"More than {limit} bytes.");

            hash?.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            progress?.Report(total);
        }
    }
}
