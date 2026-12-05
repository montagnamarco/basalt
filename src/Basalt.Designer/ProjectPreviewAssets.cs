using System.Reflection;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Utilities;

namespace Basalt.Designer;

/// <summary>Resolves resources against the assemblies for the current preview build.</summary>
internal sealed class ProjectPreviewAssets(Assembly assembly, IAssetLoader fallback) : IAssetLoader
{
    private const string Manifest = "!AvaloniaResources";
    private readonly Dictionary<string, ResourceIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);

    internal static IDisposable? Enter(Assembly? assembly)
    {
        if (assembly is null || AvaloniaLocator.Current.GetService(typeof(IAssetLoader)) is not IAssetLoader fallback)
            return null;

        var scope = AvaloniaLocator.EnterScope();
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new ProjectPreviewAssets(assembly, fallback));
        return scope;
    }

    public bool Exists(Uri uri, Uri? baseUri = null) =>
        Resolve(uri, baseUri) is { } local ? local.Index.Entries.ContainsKey(AssetPath(local.Uri)) : fallback.Exists(uri, baseUri);

    public Stream Open(Uri uri, Uri? baseUri = null) => OpenAndGetAssembly(uri, baseUri).Item1;

    public (Stream, Assembly) OpenAndGetAssembly(Uri uri, Uri? baseUri = null)
    {
        if (Resolve(uri, baseUri) is not { } local)
            return fallback.OpenAndGetAssembly(uri, baseUri);

        var index = local.Index;
        if (!index.Entries.TryGetValue(AssetPath(local.Uri), out var entry)
            || index.Assembly.GetManifestResourceStream(Manifest) is not { } resource)
            throw new FileNotFoundException($"The resource {local.Uri} could not be found.");

        using (resource)
        {
            resource.Position = index.DataStart + entry.Offset;
            var bytes = new byte[entry.Size];
            resource.ReadExactly(bytes);
            return (new MemoryStream(bytes, writable: false), index.Assembly);
        }
    }

    public Assembly? GetAssembly(Uri uri, Uri? baseUri = null) =>
        Resolve(uri, baseUri)?.Index.Assembly ?? fallback.GetAssembly(uri, baseUri);

    public IEnumerable<Uri> GetAssets(Uri uri, Uri? baseUri = null)
    {
        if (Resolve(uri, baseUri) is not { } local)
            return fallback.GetAssets(uri, baseUri);

        var folder = AssetPath(local.Uri).TrimEnd('/') + "/";
        return local.Index.Entries.Keys
            .Where(path => path.StartsWith(folder, StringComparison.Ordinal))
            .Select(path => new Uri(local.Uri, string.Join("/", path.Split('/').Select(Uri.EscapeDataString))));
    }

    public void SetDefaultAssembly(Assembly value) => fallback.SetDefaultAssembly(value);
    public void InvalidateAssemblyCache(string name) => fallback.InvalidateAssemblyCache(name);
    public void InvalidateAssemblyCache() => fallback.InvalidateAssemblyCache();

    private (Uri Uri, ResourceIndex Index)? Resolve(Uri uri, Uri? baseUri)
    {
        if (!uri.IsAbsoluteUri && baseUri is not null)
            uri = new Uri(baseUri, uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != "avares" || uri.Host.Length == 0)
            return null;

        if (!_indexes.TryGetValue(uri.Host, out var index))
        {
            var owner = ResolveAssembly(uri.Host);
            if (owner is null)
                return null;

            index = ReadIndex(owner);
            _indexes.Add(uri.Host, index);
        }

        return (uri, index);
    }

    private Assembly? ResolveAssembly(string name)
    {
        if (string.Equals(name, assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
            return assembly;

        if (AssemblyLoadContext.GetLoadContext(assembly) is not { IsCollectible: true } context)
            return null;

        // Avalonia's shared loader caches assemblies by name across builds.
        try
        {
            var dependency = context.LoadFromAssemblyName(new AssemblyName { Name = name });
            return AssemblyLoadContext.GetLoadContext(dependency) == context ? dependency : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static ResourceIndex ReadIndex(Assembly owner)
    {
        var entries = new Dictionary<string, AvaloniaResourcesIndexEntry>(StringComparer.Ordinal);
        using var resource = owner.GetManifestResourceStream(Manifest);
        if (resource is null)
            return new ResourceIndex(owner, 0, entries);

        using var reader = new BinaryReader(resource, System.Text.Encoding.UTF8, leaveOpen: true);
        var indexLength = reader.ReadInt32();
        var dataStart = resource.Position + indexLength;
        foreach (var entry in AvaloniaResourcesIndexReaderWriter.ReadIndex(resource))
        {
            if (entry.Path is { Length: > 0 } path)
                entries.Add("/" + path.TrimStart('/'), entry);
        }

        return new ResourceIndex(owner, dataStart, entries);
    }

    private sealed record ResourceIndex(
        Assembly Assembly, long DataStart, Dictionary<string, AvaloniaResourcesIndexEntry> Entries);

    private static string AssetPath(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath);
}
