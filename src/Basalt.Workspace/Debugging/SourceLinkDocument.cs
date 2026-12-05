using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using System.Text.Json;

namespace Basalt.Workspace.Debugging;

/// <summary>A Source Link URL bound to the checksum of a compiler document.</summary>
internal sealed record SourceLinkDocument(Uri Url, Guid HashAlgorithm, byte[] Hash)
{
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid Sha256Kind = new("8829D00F-11B8-4213-878B-770E8597AC16");
    private static readonly Guid Sha1Kind = new("FF1816EC-AA5E-4D10-87F7-6F4963833460");

    internal static SourceLinkDocument? Read(string assemblyPath, string documentPath) =>
        EmbeddedDebugSource.ReadSymbols(assemblyPath, reader => FindDocument(reader, documentPath));

    internal bool Matches(ReadOnlySpan<byte> content) =>
        Hash.AsSpan().SequenceEqual(HashAlgorithm == Sha256Kind ? SHA256.HashData(content) : SHA1.HashData(content));

    private static SourceLinkDocument? FindDocument(MetadataReader reader, string documentPath)
    {
        foreach (var handle in reader.Documents)
        {
            var document = reader.GetDocument(handle);
            if (!reader.StringComparer.Equals(document.Name, documentPath)) continue;

            var algorithm = reader.GetGuid(document.HashAlgorithm);
            if (algorithm != Sha256Kind && algorithm != Sha1Kind) return null;

            var url = FindUrl(reader, documentPath);
            return url is null ? null : new SourceLinkDocument(url, algorithm, reader.GetBlobBytes(document.Hash));
        }

        return null;
    }

    private static Uri? FindUrl(MetadataReader reader, string documentPath)
    {
        foreach (var handle in reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(0x00000001)))
        {
            var information = reader.GetCustomDebugInformation(handle);
            if (reader.GetGuid(information.Kind) != SourceLinkKind) continue;

            var bytes = reader.GetBlobReader(information.Value);
            if (bytes.Length > 1024 * 1024) return null;

            try
            {
                using var json = JsonDocument.Parse(bytes.ReadBytes(bytes.Length));
                return ResolveUrl(json.RootElement, documentPath);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static Uri? ResolveUrl(JsonElement root, string documentPath)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("documents", out var mappings)
            || mappings.ValueKind != JsonValueKind.Object)
            return null;

        string? bestUrl = null;
        var bestPrefixLength = -1;
        foreach (var mapping in mappings.EnumerateObject())
        {
            if (mapping.Value.ValueKind != JsonValueKind.String || mapping.Value.GetString() is not { } template)
                continue;

            var wildcard = mapping.Name.IndexOf('*');
            if (wildcard < 0 && string.Equals(mapping.Name, documentPath, StringComparison.OrdinalIgnoreCase)
                && !template.Contains('*'))
                return ParseHttps(template);

            var urlWildcard = template.IndexOf('*');
            if (wildcard < 0 || wildcard != mapping.Name.Length - 1 || wildcard <= bestPrefixLength
                || !documentPath.StartsWith(mapping.Name[..wildcard], StringComparison.OrdinalIgnoreCase)
                || urlWildcard < 0 || urlWildcard != template.LastIndexOf('*'))
                continue;

            var relativePath = documentPath[wildcard..].Replace('\\', '/');
            var escaped = string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString));
            bestUrl = template.Replace("*", escaped, StringComparison.Ordinal);
            bestPrefixLength = wildcard;
        }

        return ParseHttps(bestUrl);
    }

    private static Uri? ParseHttps(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 ? url : null;
}
