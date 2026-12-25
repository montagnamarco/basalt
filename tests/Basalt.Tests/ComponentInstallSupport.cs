using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Install;

namespace Basalt.Tests;

/// <summary>One file of a test archive.</summary>
internal sealed record ArchiveFile(string Name, byte[] Content, UnixFileMode Mode = (UnixFileMode)0b110_100_100);

/// <summary>One asset of a fake GitHub release.</summary>
internal sealed record FakeAsset(string Name, byte[] Content, string? Digest);

/// <summary>
/// Stands in for GitHub: the release API, the download address that redirects
/// to a storage host, and the storage host. Records every request so a test
/// can say what was and was not fetched.
/// </summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    private readonly Dictionary<string, (string Tag, bool Prerelease, FakeAsset[] Assets)> _releases = [];
    private readonly Dictionary<string, byte[]> _storage = [];

    public List<Uri> Requests { get; } = [];

    /// <summary>Replaces the answer for the asset's download (for redirects away from GitHub, slow bodies).</summary>
    public Func<Uri, HttpResponseMessage?>? Override { get; set; }

    public IEnumerable<Uri> AssetRequests =>
        Requests.Where(uri => uri.Host != "api.github.com");

    public void Publish(string repository, string tag, params FakeAsset[] assets) =>
        _releases[repository] = (tag, false, assets);

    public void PublishPrerelease(string repository, string tag, params FakeAsset[] assets) =>
        _releases[repository] = (tag, true, assets);

    public static string DigestOf(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    public static Uri DownloadUrl(string repository, string tag, string assetName) =>
        new($"https://github.com/{repository}/releases/download/{tag}/{assetName}");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;

        lock (Requests) Requests.Add(uri);

        if (Override?.Invoke(uri) is { } custom) return Task.FromResult(custom);

        if (uri.Host == "api.github.com") return Task.FromResult(ApiAnswer(uri));

        if (uri.Host == "github.com") return Task.FromResult(RedirectToStorage(uri));

        if (uri.Host == "release-assets.githubusercontent.com" && _storage.TryGetValue(uri.AbsolutePath, out var bytes))
            return Task.FromResult(Bytes(bytes));

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private HttpResponseMessage ApiAnswer(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var repository = $"{parts[1]}/{parts[2]}";

        if (!_releases.TryGetValue(repository, out var release)) return new HttpResponseMessage(HttpStatusCode.NotFound);

        var assets = new JsonArray();

        foreach (var asset in release.Assets)
        {
            assets.Add(new JsonObject
            {
                ["name"] = asset.Name,
                ["size"] = asset.Content.Length,
                ["digest"] = asset.Digest,
                ["browser_download_url"] = DownloadUrl(repository, release.Tag, asset.Name).ToString()
            });
        }

        var json = new JsonObject
        {
            ["tag_name"] = release.Tag,
            ["draft"] = false,
            ["prerelease"] = release.Prerelease,
            ["assets"] = assets
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private HttpResponseMessage RedirectToStorage(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var repository = $"{parts[0]}/{parts[1]}";
        var name = parts[^1];

        var asset = _releases[repository].Assets.Single(candidate => candidate.Name == name);
        var storagePath = $"/{Guid.NewGuid():N}/{name}";

        _storage[storagePath] = asset.Content;

        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri($"https://release-assets.githubusercontent.com{storagePath}?sig=1");

        return redirect;
    }

    public static HttpResponseMessage Bytes(byte[] content) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
}

internal static class TestArchives
{
    public static byte[] Zip(params ArchiveFile[] files)
    {
        using var memory = new MemoryStream();

        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.Name);

                // The Unix permissions live in the high half of the attributes, as Info-ZIP writes them.
                entry.ExternalAttributes = (0x8000 | (int)file.Mode) << 16;

                using var stream = entry.Open();
                stream.Write(file.Content);
            }
        }

        return memory.ToArray();
    }

    public static byte[] TarGz(params ArchiveFile[] files)
    {
        using var memory = new MemoryStream();

        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, file.Name)
                {
                    DataStream = new MemoryStream(file.Content),
                    Mode = file.Mode
                };

                writer.WriteEntry(entry);
            }
        }

        return memory.ToArray();
    }

    public static byte[] TarGzWithSymlink(string linkName, string target)
    {
        using var memory = new MemoryStream();

        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, linkName) { LinkName = target });
        }

        return memory.ToArray();
    }

    public static ArchiveFile Program(string name = "copilot-language-server", string text = "#!/bin/sh\nexit 0\n") =>
        new(name, Encoding.UTF8.GetBytes(text), (UnixFileMode)0b110_100_100);
}

/// <summary>A temporary components folder, removed with the test.</summary>
internal sealed class ComponentFolder : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "basalt-components-" + Guid.NewGuid().ToString("N"));

    public ComponentInstaller Installer(FakeGitHub github, ComponentPlatform? platform = null) =>
        new(Root, new HttpClient(github), platform ?? new ComponentPlatform("darwin", "arm64"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is harmless.
        }
    }

    /// <summary>Every file under the root, relative and sorted: what a test says is or is not on disk.</summary>
    public string[] Files() =>
        Directory.Exists(Root)
            ? Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))
                .Order()
                .ToArray()
            : [];
}
