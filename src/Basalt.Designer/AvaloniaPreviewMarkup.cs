using System.Xml.Linq;

namespace Basalt.Designer;

public static class AvaloniaPreviewMarkup
{
    /// <summary>Recognizes both file extensions used for Avalonia markup and resources.</summary>
    public static bool IsMarkupPath(string path) =>
        path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> ReadIncludes(
        string projectDirectory, string sourcePath, string sourceMarkup, string? assemblyName,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, string>? linkedSources = null)
    {
        var includes = new Dictionary<string, string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { sourcePath };
        ReadLocalIncludes(sourcePath, sourceMarkup);
        return includes;

        void ReadLocalIncludes(string documentPath, string markup)
        {
            cancellationToken.ThrowIfCancellationRequested();
            XDocument document;
            try { document = XDocument.Parse(markup); }
            catch (System.Xml.XmlException) { return; }

            var avalonia = XNamespace.Get("https://github.com/avaloniaui");
            foreach (var include in document.Descendants().Where(element =>
                         element.Name == avalonia + "ResourceInclude" || element.Name == avalonia + "StyleInclude"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = (string?)include.Attribute("Source");
                if (string.IsNullOrWhiteSpace(source) || source.StartsWith('{')
                    || !Uri.TryCreate(source, UriKind.RelativeOrAbsolute, out var sourceUri))
                    continue;

                var path = ResolveLocalPath(sourceUri, documentPath, projectDirectory, assemblyName);
                if (path is null) continue;

                var projectRelativePath = Path.GetRelativePath(projectDirectory, path);
                if (projectRelativePath.Split(Path.DirectorySeparatorChar)[0] == ".."
                    || Path.IsPathRooted(projectRelativePath)
                    || !IsMarkupPath(path)
                    || !visited.Add(path))
                    continue;

                var physicalPath = GetPhysicalPath(path, linkedSources);
                if (!File.Exists(physicalPath)) continue;

                var includedMarkup = File.ReadAllText(physicalPath);
                includes.Add(path, includedMarkup);
                ReadLocalIncludes(path, includedMarkup);
            }
        }
    }

    internal static string GetPhysicalPath(string projectPath, IReadOnlyDictionary<string, string>? linkedSources) =>
        linkedSources is not null && linkedSources.TryGetValue(projectPath, out var linkedPath)
            ? linkedPath
            : projectPath;

    private static string? ResolveLocalPath(Uri uri, string documentPath, string projectDirectory, string? assemblyName)
    {
        var source = uri.OriginalString;
        // A single leading slash refers to the current avares assembly root.
        if (source.StartsWith('/') && !source.StartsWith("//", StringComparison.Ordinal))
            return Path.GetFullPath(Uri.UnescapeDataString(source[1..]), projectDirectory);

        if (!uri.IsAbsoluteUri)
            return Path.GetFullPath(Uri.UnescapeDataString(source), Path.GetDirectoryName(documentPath)!);

        if (uri.Scheme != "avares" || !string.Equals(uri.Host, assemblyName, StringComparison.OrdinalIgnoreCase))
            return null;

        return Path.GetFullPath(Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/'), projectDirectory);
    }
}
