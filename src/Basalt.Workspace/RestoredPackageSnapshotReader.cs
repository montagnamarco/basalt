using System.Collections.Immutable;
using System.Text.Json;

namespace Basalt.Workspace;

/// <summary>Why a last-restore package snapshot is unavailable.</summary>
public enum RestoredPackageSnapshotUnavailableReason
{
    None,
    Missing,
    Unsupported,
    NotOwned,
    Unreadable
}

/// <summary>How a restored package relates to the project in one target.</summary>
public enum RestoredPackageKind
{
    Direct,
    Transitive,
    Implicit,
    Unknown
}

/// <summary>A package dependency and its requested and resolved versions.</summary>
public sealed record RestoredPackageDependency(string Id, string RequestedVersion, string? ResolvedVersion);

/// <summary>A restored package for one target.</summary>
public sealed record RestoredPackage(string Id, string Version, RestoredPackageKind Kind, ImmutableArray<RestoredPackageDependency> Dependencies);

/// <summary>A restored target framework and optional runtime identifier.</summary>
public sealed record RestoredPackageTarget(string Name, ImmutableArray<RestoredPackage> Packages);

/// <summary>A read-only view of one project's last restore.</summary>
public sealed record RestoredPackageSnapshot(string ProjectPath, string AssetsPath, ImmutableArray<RestoredPackageTarget> Targets);

/// <summary>A snapshot or the reason it could not be read.</summary>
public sealed record RestoredPackageSnapshotResult(RestoredPackageSnapshot? Snapshot, RestoredPackageSnapshotUnavailableReason UnavailableReason);

/// <summary>Reads package relationships from an existing project assets snapshot.</summary>
public static partial class RestoredPackageSnapshotReader
{
    private const int MaximumAssetsBytes = 64 * 1024 * 1024;

    /// <summary>Reads the supplied assets file, or the project's default obj/project.assets.json.</summary>
    public static Task<RestoredPackageSnapshotResult> ReadAsync(
        string projectPath, string? assetsPath = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadCoreAsync(projectPath, assetsPath, cancellationToken), cancellationToken);

    private static async Task<RestoredPackageSnapshotResult> ReadCoreAsync(
        string projectPath, string? assetsPath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullProjectPath = Path.GetFullPath(projectPath);
            var fullAssetsPath = Path.GetFullPath(assetsPath ?? Path.Combine(
                Path.GetDirectoryName(fullProjectPath)!, "obj", "project.assets.json"));
            var canonicalProject = PathIdentity.Canonical(fullProjectPath);
            var canonicalAssets = PathIdentity.Canonical(fullAssetsPath);
            await using var stream = new FileStream(fullAssetsPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16384, useAsync: true);
            var initialLength = stream.Length;
            var initialWriteTime = File.GetLastWriteTimeUtc(fullAssetsPath);
            if (initialLength > MaximumAssetsBytes) return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            while (true)
            {
                var count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                if (buffer.Length + count > MaximumAssetsBytes) return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
                await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Length != initialLength || buffer.Length != initialLength
                || File.GetLastWriteTimeUtc(fullAssetsPath) != initialWriteTime)
                return Unavailable(RestoredPackageSnapshotUnavailableReason.Unreadable);
            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 128 });
            return ParseSnapshot(document.RootElement, fullProjectPath, canonicalProject, canonicalAssets, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Missing);
        }
        catch (DirectoryNotFoundException)
        {
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Missing);
        }
        catch (JsonException)
        {
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException or InvalidOperationException)
        {
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Unreadable);
        }
    }

    private static RestoredPackageSnapshotResult Unavailable(RestoredPackageSnapshotUnavailableReason reason) => new(null, reason);
}
