using System.Security.Cryptography;

namespace Basalt.Core.Platform;

/// <summary>Identifies the package bytes independently of their NuGet versions or location.</summary>
public static class PackageFeedFingerprint
{
    /// <summary>Returns a cache key for an ordered set of package archives.</summary>
    public static string ForArchives(IEnumerable<string> archives)
    {
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var archive in archives)
        {
            using var package = File.OpenRead(archive);
            fingerprint.AppendData(SHA256.HashData(package));
        }

        return Convert.ToHexString(fingerprint.GetHashAndReset().AsSpan(0, 16)).ToLowerInvariant();
    }
}
