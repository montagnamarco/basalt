using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Basalt.Workspace.Ai.Install;

/// <summary>
/// Downloads a component from its official GitHub release into the IDE's own
/// data folder, after the caller has shown the user what is about to happen.
///
/// The steps are separate on purpose. <see cref="ResolveLatestAsync"/> reads
/// release metadata only and returns an offer; nothing of the asset itself is
/// fetched until <see cref="InstallAsync"/> is called with that offer, which is
/// the caller's confirmation. Nothing is installed globally, no PATH is
/// edited, no shell is involved, and nothing is checked for updates unless
/// <see cref="CheckForUpdateAsync"/> is called.
/// </summary>
/// <remarks>
/// Layout: <c>&lt;root&gt;/&lt;component&gt;/&lt;version&gt;/...</c> and a
/// <c>current.json</c> pointer beside the versions. A new version is unpacked
/// and checked in a staging folder, moved next to the old one, and only then
/// does the pointer change, so a failure at any step leaves the working
/// version as it was. The macOS quarantine attribute and code signatures are
/// never touched: this code only writes files.
/// </remarks>
public sealed partial class ComponentInstaller : IDisposable
{
    private const string PointerFileName = "current.json";
    private const string StagingFolderName = ".staging";
    private const long MaximumMetadataBytes = 4 * 1024 * 1024;

    private readonly GitHubDownloader _downloader;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ComponentPlatform _platform;

    /// <param name="rootFolder">The components folder; see <see cref="DefaultRootFolder"/>.</param>
    /// <param name="http">A client for tests; one that refuses redirects is created when absent.</param>
    /// <param name="platform">The machine to choose assets for; this one when absent.</param>
    public ComponentInstaller(string rootFolder, HttpClient? http = null, ComponentPlatform? platform = null)
    {
        RootFolder = Path.GetFullPath(rootFolder);
        _ownsHttpClient = http is null;
        _http = http ?? GitHubDownloader.CreateClient();
        _downloader = new GitHubDownloader(_http);
        _platform = platform ?? ComponentPlatform.Current;
    }

    /// <summary>
    /// <c>~/.basalt/components</c>, beside the settings, the debugger and the
    /// hot-reload agent, which already live under <c>~/.basalt</c>.
    /// </summary>
    public static string DefaultRootFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".basalt",
            "components");

    /// <summary>The folder every component is installed under.</summary>
    public string RootFolder { get; }

    /// <summary>How long a stalled transfer is waited for; tests shorten it.</summary>
    internal TimeSpan StallTimeout
    {
        set => _downloader.StallTimeout = value;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }

    /// <summary>
    /// Finds the latest stable release and the asset for this machine, and
    /// returns what the user must be told. Only release metadata is fetched.
    /// </summary>
    public async Task<InstallOffer> ResolveLatestAsync(ComponentDescriptor component, CancellationToken ct = default)
    {
        var url = new Uri($"https://api.github.com/repos/{component.Repository}/releases/latest");

        var json = await _downloader
            .GetTextAsync(url, "application/vnd.github+json", MaximumMetadataBytes, ct)
            .ConfigureAwait(false);

        try
        {
            return OfferFrom(component, json);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A release document missing a field GitHub always sends is not one this code can trust.
            throw new ComponentInstallException(ComponentInstallError.NoRelease, ex.Message, ex);
        }
    }

    /// <summary>
    /// The offer for a newer release than the installed one, or null when the
    /// installed version is current. Runs only when the user asks.
    /// </summary>
    public async Task<InstallOffer?> CheckForUpdateAsync(ComponentDescriptor component, CancellationToken ct = default)
    {
        var offer = await ResolveLatestAsync(component, ct).ConfigureAwait(false);

        if (GetInstalled(component) is not { } installed) return offer;

        return IsNewer(offer.Version, installed.Version) ? offer : null;
    }

    /// <summary>
    /// Downloads, verifies, unpacks and activates what <paramref name="offer"/> describes.
    /// Call this only after the user agreed to the offer.
    /// </summary>
    public async Task<InstalledComponent> InstallAsync(
        InstallOffer offer, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var component = offer.Component;

        RefuseUnsafeOffer(offer);

        var stagingFolder = Path.Combine(RootFolder, StagingFolderName, Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(stagingFolder);

            var expected = await ExpectedDigestAsync(offer, ct).ConfigureAwait(false);

            var archivePath = Path.Combine(stagingFolder, "download" + Path.GetExtension(offer.AssetName));
            var downloadProgress = new InlineProgress<long>(
                done => progress?.Report(new InstallProgress(InstallPhase.Downloading, done, offer.SizeBytes)));

            var actual = await _downloader
                .DownloadAsync(offer.SourceUrl, archivePath, offer.SizeBytes, component.MaxDownloadBytes,
                    downloadProgress, ct)
                .ConfigureAwait(false);

            progress?.Report(new InstallProgress(InstallPhase.Verifying, offer.SizeBytes, offer.SizeBytes));

            // Constant-time is not needed (both values are public), but a case difference must not matter.
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new ComponentInstallException(
                    ComponentInstallError.ChecksumMismatch, $"{offer.AssetName}: expected {expected}, got {actual}.");

            ct.ThrowIfCancellationRequested();

            var unpackedFolder = Path.Combine(stagingFolder, "content");
            var extractProgress = new InlineProgress<long>(
                done => progress?.Report(new InstallProgress(InstallPhase.Extracting, done, 0)));

            await Task.Run(
                    () => ArchiveExtractor.Extract(
                        archivePath, ArchiveExtractor.KindOf(offer.AssetName), unpackedFolder,
                        component.MaxExtractedBytes, extractProgress, ct),
                    ct)
                .ConfigureAwait(false);

            var executable = FindExecutable(component, unpackedFolder)
                             ?? throw new ComponentInstallException(
                                 ComponentInstallError.ExecutableMissing, component.ExecutableFileName(_platform));

            ArchiveExtractor.MakeExecutable(executable);

            // Last chance to stop: from here on the folders change, and a half-done activation is worse than a finished one.
            ct.ThrowIfCancellationRequested();

            progress?.Report(new InstallProgress(InstallPhase.Finishing, 0, 0));

            return Activate(component, offer.Version, unpackedFolder, Path.GetRelativePath(unpackedFolder, executable));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ComponentInstallException(ComponentInstallError.Io, ex.Message, ex);
        }
        finally
        {
            DeleteQuietly(stagingFolder);
        }
    }

    /// <summary>The installed version, or null when none is installed or what is there is damaged.</summary>
    public InstalledComponent? GetInstalled(ComponentDescriptor component)
    {
        var pointerPath = Path.Combine(RootFolder, component.Id, PointerFileName);

        try
        {
            if (!File.Exists(pointerPath)) return null;

            using var document = JsonDocument.Parse(File.ReadAllText(pointerPath));

            var version = document.RootElement.GetProperty("version").GetString();
            var executable = document.RootElement.GetProperty("executable").GetString();

            if (version is null || executable is null || !SafeName().IsMatch(version)) return null;

            var folder = Path.Combine(RootFolder, component.Id, version);
            var executablePath = Path.GetFullPath(Path.Combine(folder, executable));

            // A pointer edited to name a file elsewhere must not make the IDE launch it.
            if (!executablePath.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !File.Exists(executablePath)) return null;

            return new InstalledComponent(component, version, folder, executablePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                      or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the component and every version of it. The caller stops the
    /// program first: on Windows a running executable cannot be deleted.
    /// </summary>
    public void Uninstall(ComponentDescriptor component)
    {
        var folder = Path.Combine(RootFolder, component.Id);

        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ComponentInstallException(ComponentInstallError.Io, ex.Message, ex);
        }
    }

    internal InstallOffer OfferFrom(ComponentDescriptor component, string releaseJson)
    {
        using var document = ParseRelease(releaseJson);

        var release = document.RootElement;

        if (IsFlagSet(release, "draft") || IsFlagSet(release, "prerelease"))
            throw new ComponentInstallException(ComponentInstallError.NoRelease, component.Repository);

        var tag = release.GetProperty("tag_name").GetString() ?? "";
        var version = tag.TrimStart('v');

        if (!SafeName().IsMatch(version))
            throw new ComponentInstallException(ComponentInstallError.NoRelease, $"Unusable tag '{tag}'.");

        var assetName = component.AssetNameFor(_platform, version)
                        ?? throw new ComponentInstallException(
                            ComponentInstallError.NoAssetForPlatform, $"{_platform.Os}-{_platform.Architecture}");

        var assets = release.GetProperty("assets").EnumerateArray().ToList();

        var asset = assets.FirstOrDefault(candidate => candidate.GetProperty("name").GetString() == assetName);

        if (asset.ValueKind != JsonValueKind.Object)
            throw new ComponentInstallException(ComponentInstallError.NoAssetForPlatform, assetName);

        var sourceUrl = new Uri(asset.GetProperty("browser_download_url").GetString() ?? "");
        var size = asset.GetProperty("size").GetInt64();

        if (!GitHubDownloader.IsAllowed(sourceUrl))
            throw new ComponentInstallException(ComponentInstallError.UnsafeRedirect, sourceUrl.ToString());

        if (size <= 0 || size > component.MaxDownloadBytes)
            throw new ComponentInstallException(ComponentInstallError.TooLarge, $"{assetName}: {size} bytes");

        var digest = DigestOf(asset);
        var checksumUrl = digest is null ? ChecksumUrlOf(component, assets) : null;

        // An archive nobody vouches for is not installed: the sum is the only thing that tells it from a swapped file.
        if (digest is null && checksumUrl is null)
            throw new ComponentInstallException(ComponentInstallError.NoChecksum, assetName);

        return new InstallOffer(
            component,
            version,
            assetName,
            sourceUrl,
            size,
            component.LicenseUrl,
            Path.Combine(RootFolder, component.Id, version),
            digest,
            checksumUrl);
    }

    private static bool IsFlagSet(JsonElement release, string name) =>
        release.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    private static JsonDocument ParseRelease(string releaseJson)
    {
        try
        {
            return JsonDocument.Parse(releaseJson);
        }
        catch (JsonException ex)
        {
            throw new ComponentInstallException(ComponentInstallError.NoRelease, ex.Message, ex);
        }
    }

    /// <summary>The <c>sha256:&lt;hex&gt;</c> value GitHub computes for every asset, as bare hex.</summary>
    private static string? DigestOf(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String) return null;

        var text = digest.GetString() ?? "";

        return text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && Sha256Hex().IsMatch(text[7..])
            ? text[7..].ToLowerInvariant()
            : null;
    }

    private static Uri? ChecksumUrlOf(ComponentDescriptor component, List<JsonElement> assets)
    {
        if (component.ChecksumAssetName is null) return null;

        var asset = assets.FirstOrDefault(candidate =>
            candidate.GetProperty("name").GetString() == component.ChecksumAssetName);

        if (asset.ValueKind != JsonValueKind.Object) return null;

        var url = new Uri(asset.GetProperty("browser_download_url").GetString() ?? "");

        return GitHubDownloader.IsAllowed(url) ? url : null;
    }

    private async Task<string> ExpectedDigestAsync(InstallOffer offer, CancellationToken ct)
    {
        if (offer.ExpectedSha256 is { } published) return published;

        if (offer.ChecksumUrl is not { } checksumUrl)
            throw new ComponentInstallException(ComponentInstallError.NoChecksum, offer.AssetName);

        var text = await _downloader
            .GetTextAsync(checksumUrl, "application/octet-stream", MaximumMetadataBytes, ct)
            .ConfigureAwait(false);

        // The sha256sum format: "<hex>  <name>" (a "*" before the name marks binary mode).
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 2 && parts[1].TrimStart('*').Trim() == offer.AssetName && Sha256Hex().IsMatch(parts[0]))
                return parts[0].ToLowerInvariant();
        }

        throw new ComponentInstallException(ComponentInstallError.NoChecksum, offer.AssetName);
    }

    private static void RefuseUnsafeOffer(InstallOffer offer)
    {
        if (!GitHubDownloader.IsAllowed(offer.SourceUrl))
            throw new ComponentInstallException(ComponentInstallError.UnsafeRedirect, offer.SourceUrl.ToString());

        if (offer.SizeBytes <= 0 || offer.SizeBytes > offer.Component.MaxDownloadBytes)
            throw new ComponentInstallException(ComponentInstallError.TooLarge, $"{offer.SizeBytes} bytes");

        if (!SafeName().IsMatch(offer.Version) || Path.GetFileName(offer.AssetName) != offer.AssetName)
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, offer.AssetName);
    }

    /// <summary>The program inside the unpacked folder: at the top, or one level down.</summary>
    private string? FindExecutable(ComponentDescriptor component, string unpackedFolder)
    {
        var fileName = component.ExecutableFileName(_platform);

        var atTop = Path.Combine(unpackedFolder, fileName);

        if (File.Exists(atTop)) return atTop;

        return Directory.EnumerateDirectories(unpackedFolder)
            .Select(directory => Path.Combine(directory, fileName))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Puts the verified folder next to the older ones, then points at it.
    /// The older version keeps working until the pointer moves.
    /// </summary>
    private InstalledComponent Activate(
        ComponentDescriptor component, string version, string unpackedFolder, string executableRelativePath)
    {
        var componentFolder = Path.Combine(RootFolder, component.Id);
        var versionFolder = Path.Combine(componentFolder, version);

        Directory.CreateDirectory(componentFolder);

        var replaced = PlaceVersionFolder(componentFolder, versionFolder, unpackedFolder);

        try
        {
            WritePointer(componentFolder, version, executableRelativePath);
        }
        catch
        {
            RestoreReplaced(versionFolder, replaced);
            throw;
        }

        if (replaced is not null) DeleteQuietly(replaced);

        PruneOtherVersions(componentFolder, version);

        return new InstalledComponent(
            component, version, versionFolder, Path.Combine(versionFolder, executableRelativePath));
    }

    /// <summary>
    /// Moves the new folder in. A folder of the same version (a repair) is
    /// set aside rather than deleted, so a failed move can put it back.
    /// </summary>
    private static string? PlaceVersionFolder(string componentFolder, string versionFolder, string unpackedFolder)
    {
        string? replaced = null;

        if (Directory.Exists(versionFolder))
        {
            replaced = Path.Combine(componentFolder, $".replaced-{Guid.NewGuid():N}");
            Directory.Move(versionFolder, replaced);
        }

        try
        {
            Directory.Move(unpackedFolder, versionFolder);
        }
        catch
        {
            RestoreReplaced(versionFolder, replaced);
            throw;
        }

        return replaced;
    }

    private static void RestoreReplaced(string versionFolder, string? replaced)
    {
        if (replaced is null) return;

        DeleteQuietly(versionFolder);
        Directory.Move(replaced, versionFolder);
    }

    /// <summary>Writes the pointer through a temporary file, so a reader never sees half of it.</summary>
    private static void WritePointer(string componentFolder, string version, string executableRelativePath)
    {
        var pointerPath = Path.Combine(componentFolder, PointerFileName);
        var temporaryPath = pointerPath + $".{Guid.NewGuid():N}.tmp";

        var content = JsonSerializer.Serialize(new { version, executable = executableRelativePath });

        File.WriteAllText(temporaryPath, content, new UTF8Encoding(false));
        File.Move(temporaryPath, pointerPath, overwrite: true);
    }

    /// <summary>
    /// Deletes the versions the pointer no longer names. A folder that cannot
    /// be removed (a program still running from it on Windows) is left for the next update.
    /// </summary>
    private static void PruneOtherVersions(string componentFolder, string currentVersion)
    {
        foreach (var directory in Directory.EnumerateDirectories(componentFolder))
        {
            if (Path.GetFileName(directory) != currentVersion) DeleteQuietly(directory);
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind, and removed by the next install or uninstall.
        }
    }

    private static bool IsNewer(string candidate, string installed)
    {
        if (Version.TryParse(candidate, out var candidateVersion) && Version.TryParse(installed, out var installedVersion))
            return candidateVersion > installedVersion;

        return !string.Equals(candidate, installed, StringComparison.Ordinal);
    }

    /// <summary>A version that is safe to use as a folder name.</summary>
    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z._+-]{0,63}$")]
    private static partial Regex SafeName();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>
    /// Reports on the calling thread. <see cref="Progress{T}"/> posts every
    /// report to the thread pool, which would reorder them and let the last
    /// ones arrive after the installation has finished; the caller's own
    /// progress object decides which thread the user interface hears it on.
    /// </summary>
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
