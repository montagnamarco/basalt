namespace Basalt.Workspace.Ai.Install;

/// <summary>
/// A program the IDE may download from an official GitHub release.
///
/// The descriptor is the whole of what is trusted about a component: which
/// repository, which asset for which machine, how large it may be. The names
/// were read from the live release metadata of each repository, not guessed.
/// </summary>
public sealed class ComponentDescriptor
{
    /// <summary>The folder name under the components folder; never shown.</summary>
    public required string Id { get; init; }

    /// <summary>The name the user reads.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The <c>owner/name</c> of the GitHub repository whose releases are used.</summary>
    public required string Repository { get; init; }

    /// <summary>Where the licence of the component can be read.</summary>
    public required Uri LicenseUrl { get; init; }

    /// <summary>The program inside the archive, without <c>.exe</c>.</summary>
    public required string ExecutableName { get; init; }

    /// <summary>
    /// The asset name for a platform and a version (without a leading <c>v</c>),
    /// or null when the release has no build for it.
    /// </summary>
    public required Func<ComponentPlatform, string, string?> AssetNameFor { get; init; }

    /// <summary>
    /// An asset listing SHA-256 sums, used only when the release does not
    /// publish a digest for the archive itself.
    /// </summary>
    public string? ChecksumAssetName { get; init; }

    /// <summary>The largest archive that is accepted, whatever the release claims.</summary>
    public required long MaxDownloadBytes { get; init; }

    /// <summary>The most the archive may expand to; guards against decompression bombs.</summary>
    public required long MaxExtractedBytes { get; init; }

    /// <summary>The file name of the program on a platform.</summary>
    public string ExecutableFileName(ComponentPlatform platform) =>
        platform.IsWindows ? ExecutableName + ".exe" : ExecutableName;
}

/// <summary>The components the IDE knows how to install.</summary>
public static class ComponentCatalog
{
    /// <summary>The native language server behind Copilot inline suggestions (no Node needed).</summary>
    /// <remarks>
    /// Release 1.583.0 ships <c>copilot-language-server-{darwin|linux|win32}-{arm64|x64}-{version}.zip</c>,
    /// each about 140 MB, with the digest published in the release API.
    /// </remarks>
    public static ComponentDescriptor CopilotLanguageServer { get; } = new()
    {
        Id = "copilot-language-server",
        DisplayName = "GitHub Copilot language server",
        Repository = "github/copilot-language-server-release",
        LicenseUrl = new Uri("https://github.com/github/copilot-language-server-release/blob/main/LICENSE"),
        ExecutableName = "copilot-language-server",
        AssetNameFor = (platform, version) => platform.Architecture is "x64" or "arm64"
            ? $"copilot-language-server-{platform.Os}-{platform.Architecture}-{version}.zip"
            : null,
        MaxDownloadBytes = 400L * 1024 * 1024,
        MaxExtractedBytes = 1536L * 1024 * 1024
    };

    /// <summary>The GitHub Copilot command-line program.</summary>
    /// <remarks>
    /// Release v1.0.129 ships <c>copilot-{os}-{arch}.tar.gz</c> (<c>.zip</c> on Windows), about 170 MB,
    /// holding the single program <c>copilot</c>, plus a <c>SHA256SUMS.txt</c>.
    /// </remarks>
    public static ComponentDescriptor CopilotCli { get; } = new()
    {
        Id = "copilot-cli",
        DisplayName = "GitHub Copilot CLI",
        Repository = "github/copilot-cli",
        LicenseUrl = new Uri("https://github.com/github/copilot-cli/blob/main/LICENSE.md"),
        ExecutableName = "copilot",
        AssetNameFor = (platform, _) =>
        {
            if (platform.Architecture is not ("x64" or "arm64")) return null;

            var os = platform.Os == "linux" && platform.IsMusl ? "linuxmusl" : platform.Os;
            var extension = platform.IsWindows ? "zip" : "tar.gz";

            return $"copilot-{os}-{platform.Architecture}.{extension}";
        },
        ChecksumAssetName = "SHA256SUMS.txt",
        MaxDownloadBytes = 400L * 1024 * 1024,
        MaxExtractedBytes = 1536L * 1024 * 1024
    };

    /// <summary>Every component, for the settings page that lists them.</summary>
    public static IReadOnlyList<ComponentDescriptor> All { get; } = [CopilotLanguageServer, CopilotCli];
}
