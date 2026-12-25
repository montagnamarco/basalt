namespace Basalt.Workspace.Ai.Install;

/// <summary>What the user is asked to agree to before anything is downloaded.</summary>
/// <param name="Component">Which program.</param>
/// <param name="Version">The release, without a leading <c>v</c>.</param>
/// <param name="AssetName">The file that will be downloaded.</param>
/// <param name="SourceUrl">Where it comes from (a GitHub release asset).</param>
/// <param name="SizeBytes">Its size as the release declares it.</param>
/// <param name="LicenseUrl">Where the licence can be read.</param>
/// <param name="InstallFolder">The folder it will end up in.</param>
/// <param name="ExpectedSha256">The digest GitHub publishes for the asset, or null when a checksum file is used.</param>
/// <param name="ChecksumUrl">The checksum file to use when there is no digest.</param>
public sealed record InstallOffer(
    ComponentDescriptor Component,
    string Version,
    string AssetName,
    Uri SourceUrl,
    long SizeBytes,
    Uri LicenseUrl,
    string InstallFolder,
    string? ExpectedSha256,
    Uri? ChecksumUrl)
{
    /// <summary>The host the bytes come from, shown so the user can see it is GitHub.</summary>
    public string SourceHost => SourceUrl.Host;
}

/// <summary>A component that is installed and ready to start.</summary>
/// <param name="Component">Which program.</param>
/// <param name="Version">The version the pointer names.</param>
/// <param name="Folder">The versioned folder.</param>
/// <param name="ExecutablePath">The program to start.</param>
public sealed record InstalledComponent(
    ComponentDescriptor Component, string Version, string Folder, string ExecutablePath);

/// <summary>What an installation is doing.</summary>
public enum InstallPhase
{
    /// <summary>Fetching the archive.</summary>
    Downloading,

    /// <summary>Comparing its SHA-256 with the published one.</summary>
    Verifying,

    /// <summary>Unpacking it.</summary>
    Extracting,

    /// <summary>Moving it into place.</summary>
    Finishing
}

/// <summary>Progress of an installation; <paramref name="TotalBytes"/> is known for a download.</summary>
public readonly record struct InstallProgress(InstallPhase Phase, long BytesDone, long TotalBytes);

/// <summary>Why an installation could not be done, so the UI can say it in the user's language.</summary>
public enum ComponentInstallError
{
    /// <summary>GitHub could not be reached or answered with an error.</summary>
    Network,

    /// <summary>The repository has no stable release.</summary>
    NoRelease,

    /// <summary>The release has no build for this operating system or processor.</summary>
    NoAssetForPlatform,

    /// <summary>The release publishes nothing the download can be checked against.</summary>
    NoChecksum,

    /// <summary>The download is not the file GitHub published.</summary>
    ChecksumMismatch,

    /// <summary>The download or its contents are larger than the component may be.</summary>
    TooLarge,

    /// <summary>A link led away from GitHub or away from HTTPS.</summary>
    UnsafeRedirect,

    /// <summary>The archive tries to write outside its folder or holds something that is not a file.</summary>
    UnsafeArchive,

    /// <summary>The archive cannot be read.</summary>
    ArchiveInvalid,

    /// <summary>The archive does not hold the program.</summary>
    ExecutableMissing,

    /// <summary>The folders could not be written.</summary>
    Io
}

/// <summary>An installation step failed in a way that is the user's to read about.</summary>
public sealed class ComponentInstallException(ComponentInstallError reason, string detail, Exception? inner = null)
    : Exception($"{reason}: {detail}", inner)
{
    /// <summary>What went wrong, as a category.</summary>
    public ComponentInstallError Reason { get; } = reason;

    /// <summary>The specific file, host or status, in English, for the log and the message.</summary>
    public string Detail { get; } = detail;
}
