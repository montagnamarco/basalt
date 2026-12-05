using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Basalt.Workspace.Debugging;

/// <summary>Reads a document embedded by the compiler in an assembly's matching Portable PDB.</summary>
internal static class EmbeddedDebugSource
{
    private static readonly Guid EmbeddedSourceKind = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
    private const int MaximumSourceBytes = 16 * 1024 * 1024;

    internal static byte[]? Read(string assemblyPath, string documentPath) =>
        ReadSymbols(assemblyPath, reader => FindSource(reader, documentPath));

    internal static TResult? ReadSymbols<TResult>(string assemblyPath, Func<MetadataReader, TResult?> read)
        where TResult : class
    {
        try
        {
            using var assembly = OpenRead(assemblyPath);
            using var executable = new PEReader(assembly);
            if (!executable.TryOpenAssociatedPortablePdb(assemblyPath, OpenRead, out var provider, out _)
                || provider is null)
                return null;

            using (provider)
            {
                return read(provider.GetMetadataReader());
            }
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException
            or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static Stream OpenRead(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static byte[]? FindSource(MetadataReader reader, string documentPath)
    {
        foreach (var handle in reader.Documents)
        {
            var document = reader.GetDocument(handle);
            if (!reader.StringComparer.Equals(document.Name, documentPath)) continue;

            foreach (var informationHandle in reader.GetCustomDebugInformation(handle))
            {
                var information = reader.GetCustomDebugInformation(informationHandle);
                if (reader.GetGuid(information.Kind) == EmbeddedSourceKind)
                    return DecodeSource(reader.GetBlobReader(information.Value));
            }

            return null;
        }

        return null;
    }

    private static byte[]? DecodeSource(BlobReader blob)
    {
        var uncompressedSize = blob.ReadInt32();
        if (uncompressedSize < 0 || uncompressedSize > MaximumSourceBytes
            || blob.RemainingBytes > MaximumSourceBytes)
            return null;

        var content = blob.ReadBytes(blob.RemainingBytes);
        if (uncompressedSize == 0) return content;

        // The size in the PDB bounds the allocation. Read one more byte to reject an inconsistent size.
        using var compressed = new MemoryStream(content, writable: false);
        using var decompressor = new DeflateStream(compressed, CompressionMode.Decompress);
        var source = new byte[uncompressedSize];
        decompressor.ReadExactly(source);
        return decompressor.ReadByte() == -1 ? source : null;
    }
}
