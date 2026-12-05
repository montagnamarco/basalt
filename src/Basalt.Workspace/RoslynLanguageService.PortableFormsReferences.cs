using Microsoft.CodeAnalysis;

namespace Basalt.Workspace;

public sealed partial class RoslynLanguageService
{
    private static readonly HashSet<string> PortableFormsProjects = new(PathIdentity.Comparer)
    {
        "Basalt.Accessibility", "Basalt.Drawing", "Basalt.Forms", "Basalt.Forms.Primitives",
        "Basalt.Forms.VisualBasic", "Basalt.Windows.Extensions"
    };

    private static Solution SupplyPortableFormsReferences(Solution solution, string sourceRoot, CancellationToken ct)
    {
        foreach (var consumer in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            var framework = Path.GetFileName(Path.GetDirectoryName(consumer.OutputFilePath));
            if (consumer.Language != LanguageNames.VisualBasic || framework is not ("net10.0" or "net11.0"))
                continue;

            foreach (var reference in consumer.ProjectReferences)
            {
                var dependency = solution.GetProject(reference.ProjectId);
                if (dependency is not { SupportsCompilation: false, FilePath: { } projectPath, OutputFilePath: { } outputPath })
                    continue;

                var name = Path.GetFileNameWithoutExtension(projectPath);
                if (!PortableFormsProjects.Contains(name)
                    || !PathIdentity.Comparer.Equals(projectPath, Path.Combine(sourceRoot, name, Path.GetFileName(projectPath))))
                    continue;

                // This VB workspace cannot compile the C# source dependencies. Their assets
                // for a custom solution configuration appear only after a full build.
                if (File.Exists(outputPath) || File.Exists(dependency.OutputRefFilePath)) continue;

                var path = FindPortableFormsReference(projectPath, outputPath, framework);
                if (path is null) continue;

                var properties = MetadataReferenceProperties.Assembly
                    .WithAliases(reference.Aliases)
                    .WithEmbedInteropTypes(reference.EmbedInteropTypes);
                solution = solution.AddMetadataReference(consumer.Id, MetadataReference.CreateFromFile(path, properties));
            }
        }

        return solution;
    }

    internal static string? FindPortableFormsReference(string projectPath, string outputPath, string framework)
    {
        var assemblyName = Path.GetFileName(outputPath);
        var defaultRoot = Path.Combine(Path.GetDirectoryName(projectPath)!, "bin");
        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        var configurationDirectory = Path.GetDirectoryName(outputDirectory);
        var configuredRoot = Path.GetFileName(outputDirectory) == framework
            ? Path.GetDirectoryName(configurationDirectory)
            : configurationDirectory;
        var outputRoots = new[] { configuredRoot ?? defaultRoot, defaultRoot, Path.Combine(defaultRoot, "winforms-net11") }
            .Distinct(PathIdentity.Comparer);

        foreach (var configuration in new[] { "Release", "Debug" })
        {
            foreach (var root in outputRoots)
            {
                var conventionalPath = Path.Combine(root, configuration, framework, assemblyName);
                if (File.Exists(conventionalPath)) return conventionalPath;

                // The SDK joins configuration and framework when artifacts output is enabled.
                var artifactsPath = Path.Combine(root, $"{configuration.ToLowerInvariant()}_{framework}", assemblyName);
                if (File.Exists(artifactsPath)) return artifactsPath;
            }
        }

        return null;
    }
}
