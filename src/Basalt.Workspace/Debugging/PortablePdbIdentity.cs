using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Basalt.Workspace.Debugging;

/// <summary>Identifies the Portable PDB associated with a managed executable.</summary>
internal sealed record PortablePdbIdentity(string FileName, BlobContentId ContentId)
{
    internal string SymbolStorePath
    {
        get
        {
            var escapedName = Uri.EscapeDataString(FileName);
            return $"{escapedName}/{ContentId.Guid:N}FFFFFFFF/{escapedName}";
        }
    }

    internal static PortablePdbIdentity? Read(string assemblyPath)
    {
        try
        {
            using var stream = File.Open(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var executable = new PEReader(stream);
            var directory = executable.ReadDebugDirectory();
            if (directory.Any(entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)) return null;

            foreach (var entry in directory)
            {
                if (entry.Type != DebugDirectoryEntryType.CodeView || !entry.IsPortableCodeView) continue;

                var codeView = executable.ReadCodeViewDebugDirectoryData(entry);
                // CodeView paths can carry directory separators from another platform.
                var fileName = codeView.Path[(codeView.Path.LastIndexOfAny(['/', '\\']) + 1)..];
                if (!fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;

                return new PortablePdbIdentity(fileName, new BlobContentId(codeView.Guid, entry.Stamp));
            }
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    internal bool Matches(Stream symbols)
    {
        try
        {
            using var provider = MetadataReaderProvider.FromPortablePdbStream(symbols, MetadataStreamOptions.LeaveOpen);
            var header = provider.GetMetadataReader().DebugMetadataHeader;
            return header is not null && new BlobContentId(header.Id) == ContentId;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
