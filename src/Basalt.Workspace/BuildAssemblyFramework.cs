using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Basalt.Workspace;

internal static class BuildAssemblyFramework
{
    internal static string? Read(string assemblyPath)
    {
        try
        {
            using var stream = File.Open(assemblyPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var portable = new PEReader(stream);
            if (!portable.HasMetadata) return null;

            var metadata = portable.GetMetadataReader();
            if (!metadata.IsAssembly) return null;

            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;

                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;

                var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (!metadata.StringComparer.Equals(type.Namespace, "System.Runtime.Versioning")
                    || !metadata.StringComparer.Equals(type.Name, "TargetFrameworkAttribute"))
                    continue;

                var value = metadata.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1) return null;

                const string prefix = ".NETCoreApp,Version=v";
                var framework = value.ReadSerializedString();
                if (framework is null || !framework.StartsWith(prefix, StringComparison.Ordinal))
                    return null;

                return Version.TryParse(framework.AsSpan(prefix.Length), out var version)
                    ? $"net{version.Major}.{version.Minor}"
                    : null;
            }
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            // The binary may be partial, native, or unavailable after the build.
        }

        return null;
    }
}
