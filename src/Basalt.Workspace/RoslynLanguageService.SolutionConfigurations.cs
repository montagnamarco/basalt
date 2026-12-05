using System.Collections.Concurrent;
using System.Collections.Immutable;
using Basalt.Workspace.Projects;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Basalt.Workspace;

public sealed partial class RoslynLanguageService
{
    private async Task LoadWorkspaceAsync(
        string path, string configuration, string? platform, ImmutableDictionary<string, string> properties,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>> mappings,
        List<string> warnings, VisualBasicProjectConstants compilerConstants, CancellationToken ct)
    {
        var selection = (Configuration: configuration, Platform: platform ?? "AnyCPU");
        var solutionKey = $"{configuration}|{platform ?? "Any CPU"}";
        var projectSelections = new Dictionary<string, (string Configuration, string Platform)>(PathIdentity.Comparer);
        foreach (var (projectPath, configurations) in mappings)
        {
            if (configurations.TryGetValue(solutionKey, out var mapped)
                && mapped.Platform.Length > 0 && mapped != selection)
                projectSelections[projectPath] = mapped;
        }

        if (projectSelections.Count == 0)
        {
            var workspace = MSBuildWorkspace.Create(EscapeProperties(properties), CreateHostServices());
            _workspace = workspace;
            workspace.RegisterWorkspaceFailedHandler(args => warnings.Add(args.Diagnostic.Message));
            if (SolutionFile.IsSolutionFile(path))
                await workspace.OpenSolutionAsync(path, compilerConstants.Logger, cancellationToken: ct).ConfigureAwait(false);
            else
                await workspace.OpenProjectAsync(path, compilerConstants.Logger, cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        var combined = new AdhocWorkspace(CreateHostServices());
        _workspace = combined;
        combined.RegisterWorkspaceFailedHandler(args => warnings.Add(args.Diagnostic.Message));
        var frameworksById = new Dictionary<ProjectId, string>();
        var propertiesById = new Dictionary<ProjectId, ImmutableDictionary<string, string>>();
        var baseInfo = await LoadSolutionInfoAsync(properties).ConfigureAwait(false);
        var projects = baseInfo.Projects.Where(project =>
            project.FilePath is null || !projectSelections.ContainsKey(project.FilePath)).ToList();
        var allVariants = baseInfo.Projects.ToList();

        // MSBuildWorkspace has one set of global properties per load. Keep only the projects
        // assigned to each evaluation, then bind references to those selected project variants.
        foreach (var group in projectSelections.GroupBy(entry => entry.Value))
        {
            var mappedProperties = properties.SetItem("Configuration", group.Key.Configuration)
                .SetItem("Platform", group.Key.Platform);
            var evaluated = await LoadSolutionInfoAsync(mappedProperties).ConfigureAwait(false);
            var paths = group.Select(entry => entry.Key).ToHashSet(PathIdentity.Comparer);
            projects.AddRange(evaluated.Projects.Where(project => project.FilePath is { } file && paths.Contains(file)));
            allVariants.AddRange(evaluated.Projects);
        }

        var variantsById = allVariants.ToDictionary(project => project.Id);
        var selectedByPath = projects.ToLookup(project => project.FilePath, PathIdentity.Comparer);
        using var frameworkEvaluation = new ProjectCollection();
        Microsoft.Build.Evaluation.Project? compatibilityProject = null;
        var configuredReferences = new Dictionary<ProjectId, HashSet<string>?>();
        var nearestFrameworks = new Dictionary<(string Consumer, string Candidates), string?>();
        var rebound = projects.Select(project => project.WithProjectReferences(
            project.ProjectReferences.Select(reference => RebindReference(project, reference))
                .OfType<ProjectReference>())).ToList();
        combined.AddSolution(SolutionInfo.Create(baseInfo.Id, baseInfo.Version, path, rebound));

        async Task<SolutionInfo> LoadSolutionInfoAsync(ImmutableDictionary<string, string> globalProperties)
        {
            var progress = new ResolvedFrameworkProgress();
            var evaluated = await new MSBuildProjectLoader(combined, EscapeProperties(globalProperties))
                .LoadSolutionInfoAsync(path, progress, compilerConstants.Logger, ct).ConfigureAwait(false);
            var frameworks = progress.Resolved.ToLookup(item => item.FilePath, PathIdentity.Comparer);
            foreach (var project in evaluated.Projects)
            {
                propertiesById.Add(project.Id, globalProperties);
                var framework = FrameworkFromProjectName(project);
                if (framework is null && project.FilePath is { } filePath)
                {
                    // A single-framework project has no qualifier in its Roslyn name.
                    var resolved = frameworks[filePath]
                        .Select(item => item.TargetFramework)
                        .OfType<string>()
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(2)
                        .ToArray();
                    if (resolved.Length == 1) framework = resolved[0];
                }

                if (framework is not null) frameworksById.Add(project.Id, framework);
            }

            return evaluated;
        }

        ProjectReference? RebindReference(ProjectInfo consumer, ProjectReference reference)
        {
            if (!variantsById.TryGetValue(reference.ProjectId, out var original)) return null;

            var candidates = selectedByPath[original.FilePath];
            var selected = candidates.FirstOrDefault(candidate =>
                candidate.Name == original.Name && !HaveDifferentFrameworks(original, candidate));
            if (selected is null)
            {
                var matchingFrameworks = candidates.Where(candidate => SameFramework(original, candidate)).Take(2).ToArray();
                if (matchingFrameworks.Length == 1) selected = matchingFrameworks[0];
            }

            if (frameworksById.TryGetValue(consumer.Id, out var consumerFramework)
                && (selected is null || candidates.Count() > 1 && !SameFramework(consumer, selected))
                && CanChooseDifferentFramework(consumer, consumerFramework, original.FilePath))
            {
                var compatible = candidates.Where(candidate =>
                    frameworksById.TryGetValue(candidate.Id, out var candidateFramework)
                    && IsCompatibleFramework(consumerFramework, candidateFramework)).ToArray();
                if (compatible.Length == 1) selected = compatible[0];
                if (compatible.Length > 1)
                {
                    var frameworks = string.Join(';', compatible.Select(candidate => frameworksById[candidate.Id]));
                    var key = (consumerFramework, frameworks);
                    if (!nearestFrameworks.TryGetValue(key, out var nearest))
                    {
                        nearest = FindNearestFramework(frameworkEvaluation, consumerFramework, frameworks);
                        nearestFrameworks.Add(key, nearest);
                    }

                    var matches = compatible.Where(candidate =>
                        frameworksById[candidate.Id].Equals(nearest, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (matches.Length == 1) selected = matches[0];
                }
            }

            return selected is null ? null : new ProjectReference(selected.Id, reference.Aliases, reference.EmbedInteropTypes);
        }

        bool CanChooseDifferentFramework(ProjectInfo consumer, string framework, string? referencePath)
        {
            if (consumer.FilePath is not { } consumerPath || referencePath is null) return false;
            if (!configuredReferences.TryGetValue(consumer.Id, out var references))
            {
                try
                {
                    var projectProperties = propertiesById[consumer.Id].SetItem("TargetFramework", framework)
                        .SetItem("SolutionDir", Path.GetDirectoryName(Path.GetFullPath(path)) + Path.DirectorySeparatorChar);
                    var evaluated = frameworkEvaluation.LoadProject(consumerPath, EscapeProperties(projectProperties), null);
                    references = evaluated.GetItems("ProjectReference")
                        .Where(item => item.GetMetadataValue("SetTargetFramework").Length > 0
                            || item.GetMetadataValue("AdditionalProperties").Length > 0
                            || item.GetMetadataValue("SkipGetTargetFrameworkProperties").Equals("true", StringComparison.OrdinalIgnoreCase))
                        .Select(item => item.GetMetadataValue("FullPath"))
                        .ToHashSet(PathIdentity.Comparer);
                }
                catch (Microsoft.Build.Exceptions.InvalidProjectFileException)
                {
                    references = null;
                }

                configuredReferences.Add(consumer.Id, references);
            }

            return references is not null && !references.Contains(referencePath);
        }

        bool IsCompatibleFramework(string consumer, string candidate)
        {
            if (!IsShortFramework(consumer) || !IsShortFramework(candidate)) return false;

            compatibilityProject ??= new Microsoft.Build.Evaluation.Project(
                Microsoft.Build.Construction.ProjectRootElement.Create(frameworkEvaluation), null, null, frameworkEvaluation);
            return bool.TryParse(compatibilityProject.ExpandString(
                $"$([MSBuild]::IsTargetFrameworkCompatible('{consumer}', '{candidate}'))"), out var compatible)
                && compatible;
        }

        bool SameFramework(ProjectInfo original, ProjectInfo candidate) =>
            frameworksById.TryGetValue(original.Id, out var originalFramework)
            && frameworksById.TryGetValue(candidate.Id, out var candidateFramework)
            && originalFramework.Equals(candidateFramework, StringComparison.OrdinalIgnoreCase);

        bool HaveDifferentFrameworks(ProjectInfo original, ProjectInfo candidate) =>
            frameworksById.TryGetValue(original.Id, out var originalFramework)
            && frameworksById.TryGetValue(candidate.Id, out var candidateFramework)
            && !originalFramework.Equals(candidateFramework, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindNearestFramework(ProjectCollection collection, string consumer, string frameworks)
    {
        var sdkDirectory = Path.GetDirectoryName(typeof(ProjectCollection).Assembly.Location);
        if (sdkDirectory is null) return null;

        var taskAssembly = Path.Combine(sdkDirectory, "NuGet.Build.Tasks.dll");
        if (!File.Exists(taskAssembly)) return null;

        // Use the SDK's own project-reference task so framework precedence matches builds.
        const string taskName = "NuGet.Build.Tasks.GetReferenceNearestTargetFrameworkTask";
        const string targetName = "SelectNearestFramework";
        var root = Microsoft.Build.Construction.ProjectRootElement.Create(collection);
        root.AddUsingTask(taskName, taskAssembly, null);
        root.AddItem("FrameworkReference", "Reference").AddMetadata("TargetFrameworks", frameworks);
        var target = root.AddTarget(targetName);
        target.Returns = "@(AssignedFrameworkReference)";
        var task = target.AddTask(taskName);
        task.SetParameter("AnnotatedProjectReferences", "@(FrameworkReference)");
        task.SetParameter("CurrentProjectTargetFramework", consumer);
        task.SetParameter("CurrentProjectTargetFrameworkProperty", consumer);
        task.AddOutputItem("AssignedProjects", "AssignedFrameworkReference");

        var project = new ProjectInstance(root, null, null, collection);
        using var manager = new BuildManager();
        var result = manager.Build(new BuildParameters(collection) { EnableNodeReuse = false },
            new BuildRequestData(project, [targetName]));
        return result.OverallResult == BuildResultCode.Success
            ? result.ResultsByTarget[targetName].Items.SingleOrDefault()?.GetMetadata("NearestTargetFramework")
            : null;
    }

    private static bool IsShortFramework(string framework) =>
        framework.Length > 0 && framework.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');

    private static string? FrameworkFromProjectName(ProjectInfo project)
    {
        var projectName = Path.GetFileNameWithoutExtension(project.FilePath);
        if (projectName is null || !project.Name.StartsWith(projectName + "(", StringComparison.Ordinal)
            || !project.Name.EndsWith(')'))
            return null;

        return project.Name[(projectName.Length + 1)..^1];
    }

    private sealed class ResolvedFrameworkProgress : IProgress<ProjectLoadProgress>
    {
        public ConcurrentBag<ProjectLoadProgress> Resolved { get; } = [];

        public void Report(ProjectLoadProgress progress)
        {
            if (progress.Operation == ProjectLoadOperation.Resolve && !string.IsNullOrWhiteSpace(progress.TargetFramework))
                Resolved.Add(progress);
        }
    }

    private static ImmutableDictionary<string, string> EscapeProperties(ImmutableDictionary<string, string> properties) =>
        properties.ToImmutableDictionary(entry => entry.Key,
            entry => WindowsDesktopProjectCompatibility.Escape(entry.Value), StringComparer.OrdinalIgnoreCase);
}
