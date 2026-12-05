using System.Net.Http;

namespace Basalt.Workspace.Debugging;

internal static class SourceLinkDownload
{
    private const int MaximumSourceBytes = 16 * 1024 * 1024;

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    internal static async Task<string?> FetchAsync(
        SourceLinkDocument document, CancellationToken cancellationToken, HttpClient? client = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var response = await (client ?? Client).GetAsync(
                document.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumSourceBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var contents = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (contents.Length + count > MaximumSourceBytes) return null;

                contents.Write(buffer, 0, count);
            }

            return document.Matches(contents.GetBuffer().AsSpan(0, (int)contents.Length))
                ? DecodeText(contents)
                : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private static string DecodeText(MemoryStream contents)
    {
        contents.Position = 0;
        using var reader = new StreamReader(contents);
        return reader.ReadToEnd();
    }
}
