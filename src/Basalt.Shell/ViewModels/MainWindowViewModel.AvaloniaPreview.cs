using System.Reflection;
using System.Runtime.Loader;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Designer;
using Basalt.Workspace;
using Basalt.Workspace.Projects;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<DesignerSession, AvaloniaPreviewRegistration> _avaloniaPreviews = [];
    internal Func<Task>? BeforeAvaloniaPreviewPublishForTests { get; set; }

    private sealed class AvaloniaPreviewRegistration(string projectPath, IReadOnlyDictionary<string, string> linkedSources)
    {
        internal string ProjectPath { get; } = projectPath;
        internal IReadOnlyDictionary<string, string> LinkedSources { get; set; } = linkedSources;
        internal long BuildId { get; set; }
        internal PreviewAssemblyContext? Context { get; set; }
        internal List<FileSystemWatcher> SourceWatchers { get; } = [];
        internal DispatcherTimer? SourceRefreshTimer { get; set; }

        internal void StopWatchingSources()
        {
            SourceRefreshTimer?.Stop();
            SourceRefreshTimer = null;
            foreach (var watcher in SourceWatchers) watcher.Dispose();
            SourceWatchers.Clear();
        }
    }

    private void RegisterAvaloniaPreview(DesignerSession session, EditorDocumentViewModel document)
    {
        var projectPath = document.OwningProjectPath ?? Explorer.FindProjectForFile(document.FilePath);
        if (projectPath is null) return;

        var linkedSources = Explorer.GetLinkedXamlSources(projectPath, includeMissing: true);
        var registration = new AvaloniaPreviewRegistration(projectPath, linkedSources);
        _avaloniaPreviews.Add(session, registration);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        session.SetPreviewProjectDirectory(projectDirectory, document.LinkedProjectFilePath,
            linkedSources, GetPreviewProjectAssemblyName(projectPath));
        WatchAvaloniaPreviewSources(projectDirectory, session, registration);

        foreach (var (builtProject, output) in _projectBuildOutputs)
        {
            if (!output.Replayable || output.Assembly is null || !PathIdentity.Same(builtProject, projectPath)) continue;
            _ = UpdateAvaloniaPreviewAsync(session, registration, output.Assembly, output.BuildId);
            break;
        }
    }

    private void WatchAvaloniaPreviewSources(
        string directory, DesignerSession session, AvaloniaPreviewRegistration registration)
    {
        var refreshDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var rebindSources = false;
        refreshDelay.Tick += (_, _) =>
        {
            refreshDelay.Stop();
            if (rebindSources)
            {
                if (SolutionExplorerViewModel.ReadDeclaredXamlLinks(registration.ProjectPath) is { } linkedSources)
                {
                    registration.LinkedSources = linkedSources;
                    session.SetPreviewLinkedSources(linkedSources);
                }

                registration.StopWatchingSources();
                WatchAvaloniaPreviewSources(directory, session, registration);
            }

            session.RefreshPreview();
        };
        registration.SourceRefreshTimer = refreshDelay;

        AddWatcher(directory, true, ["*.axaml", "*.xaml", Path.GetFileName(registration.ProjectPath)]);
        var linkedDirectories = registration.LinkedSources.Values
            .GroupBy(path => FindExistingDirectory(Path.GetDirectoryName(path)), PathIdentity.Comparer);
        foreach (var linkedDirectory in linkedDirectories)
        {
            if (linkedDirectory.Key is not { } sourceDirectory) continue;

            // A watcher rooted at a moved directory may stay attached to the old directory.
            if (Path.GetDirectoryName(sourceDirectory) is { } parentDirectory)
                AddWatcher(parentDirectory, false, [],
                    path => PathIdentity.Comparer.Equals(path, sourceDirectory), rebindOnChange: true);

            var linkedPaths = linkedDirectory.ToArray();
            if (linkedPaths.All(path => PathIdentity.Comparer.Equals(Path.GetDirectoryName(path), sourceDirectory)))
            {
                AddWatcher(sourceDirectory, false, linkedPaths.Select(Path.GetFileName).OfType<string>());
                continue;
            }

            // A whole directory can arrive with the linked file already inside it.
            AddWatcher(sourceDirectory, true, [], path => linkedPaths.Any(linkedPath => IsFileOrAncestor(path, linkedPath)));
        }

        void AddWatcher(string sourceDirectory, bool includeSubdirectories, IEnumerable<string> filters,
            Func<string, bool>? isRelevant = null, bool rebindOnChange = false)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(sourceDirectory)
                {
                    IncludeSubdirectories = includeSubdirectories,
                    NotifyFilter = rebindOnChange
                        ? NotifyFilters.DirectoryName
                        : NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                if (isRelevant is not null) watcher.NotifyFilter |= NotifyFilters.DirectoryName;
                foreach (var filter in filters.Distinct(PathIdentity.Comparer)) watcher.Filters.Add(filter);
                watcher.Changed += (_, change) => Notice(change.FullPath);
                watcher.Created += (_, change) => Notice(change.FullPath);
                watcher.Deleted += (_, change) => Notice(change.FullPath);
                watcher.Renamed += (_, change) =>
                {
                    if (isRelevant is null || isRelevant(change.FullPath) || isRelevant(change.OldFullPath))
                        Refresh(rebindOnChange || IsProjectFile(change.FullPath) || IsProjectFile(change.OldFullPath));
                };
                watcher.Error += (_, _) => Refresh(rebindOnChange || includeSubdirectories);
                watcher.EnableRaisingEvents = true;
                registration.SourceWatchers.Add(watcher);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher?.Dispose();
            }

            void Notice(string path)
            {
                if (isRelevant is null || isRelevant(path)) Refresh(rebindOnChange || IsProjectFile(path));
            }
        }

        bool IsProjectFile(string path) => PathIdentity.Comparer.Equals(registration.ProjectPath, path);

        void Refresh(bool rebindOnChange) => Dispatcher.UIThread.Post(() =>
        {
            // A notification can already be queued when the tab closes.
            if (!_avaloniaPreviews.TryGetValue(session, out var current) || !ReferenceEquals(current, registration)
                || !ReferenceEquals(registration.SourceRefreshTimer, refreshDelay))
                return;

            rebindSources |= rebindOnChange;
            refreshDelay.Stop();
            refreshDelay.Start();
        });
    }

    private static string? FindExistingDirectory(string? directory)
    {
        while (directory is not null && !Directory.Exists(directory))
            directory = Path.GetDirectoryName(directory);
        return directory;
    }

    private static bool IsFileOrAncestor(string path, string filePath)
    {
        if (PathIdentity.Comparer.Equals(path, filePath)) return true;

        var directoryPrefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        return filePath.StartsWith(directoryPrefix, PathIdentity.Comparison);
    }

    private string? GetPreviewProjectAssemblyName(string projectPath)
    {
        var project = _languageService.CurrentSolution?.Projects.FirstOrDefault(candidate =>
            candidate.FilePath is { } path && PathIdentity.Comparer.Equals(path, projectPath));

        string? assemblyName;
        try
        {
            assemblyName = project?.AssemblyName ?? ProjectProperties.Load(projectPath).AssemblyName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            assemblyName = Path.GetFileNameWithoutExtension(projectPath);
        }

        // An unevaluated MSBuild expression cannot serve as an avares authority.
        return Uri.CheckHostName(assemblyName) == UriHostNameType.Unknown ? null : assemblyName;
    }

    private void UpdateAvaloniaPreviews(string projectPath, string assemblyPath, long buildId)
    {
        foreach (var (session, registration) in _avaloniaPreviews.ToArray())
        {
            if (PathIdentity.Same(registration.ProjectPath, projectPath))
                _ = UpdateAvaloniaPreviewAsync(session, registration, assemblyPath, buildId);
        }
    }

    private void RefreshAvaloniaPreviewsAfterSave(string path)
    {
        if (!AvaloniaPreviewMarkup.IsMarkupPath(path)) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RefreshAvaloniaPreviewsAfterSave(path));
            return;
        }

        foreach (var (session, registration) in _avaloniaPreviews.ToArray())
        {
            var directory = Path.GetDirectoryName(registration.ProjectPath)!;
            var relativePath = Path.GetRelativePath(directory, path);
            var outsideProject = Path.IsPathRooted(relativePath) || relativePath.Split(Path.DirectorySeparatorChar)[0] == "..";
            if (outsideProject && !registration.LinkedSources.Values.Any(sourcePath => PathIdentity.Same(sourcePath, path)))
                continue;

            session.RefreshPreview();
        }
    }

    private void InvalidateAvaloniaPreviews(string projectPath, long buildId)
    {
        foreach (var (session, registration) in _avaloniaPreviews.ToArray())
        {
            if (!PathIdentity.Same(registration.ProjectPath, projectPath))
                continue;

            // A load already in flight must not republish a deleted build.
            registration.BuildId = buildId;
            var context = registration.Context;
            registration.Context = null;
            session.ReleasePreviewContext(refreshPreview: true);
            context?.Unload();
        }
    }

    private async Task UpdateAvaloniaPreviewAsync(DesignerSession session, AvaloniaPreviewRegistration registration,
        string assemblyPath, long buildId)
    {
        if (registration.BuildId >= buildId) return;
        registration.BuildId = buildId;

        PreviewAssemblyContext? context = null;
        try
        {
            var directory = Path.GetDirectoryName(registration.ProjectPath)!;
            var loaded = await Task.Run(() => PreviewAssemblyContext.Open(assemblyPath)).ConfigureAwait(true);
            context = loaded.Context;
            if (BeforeAvaloniaPreviewPublishForTests is { } beforePublish)
                await beforePublish().ConfigureAwait(true);
            if (!CanPublishAvaloniaPreview(session, registration, buildId)) return;

            var previous = registration.Context;
            registration.Context = context;
            context = null;
            previous?.Unload();
            session.SetPreviewContext(loaded.Assembly, directory);
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            if (CanPublishAvaloniaPreview(session, registration, buildId))
                AppendOutput(Localizer.Get(StringKeys.AvaloniaDesignerAssemblyLoadFailed,
                    Path.GetFileName(registration.ProjectPath), assemblyPath, exception.GetBaseException().Message));
        }
        finally
        {
            context?.Unload();
        }
    }

    private bool CanPublishAvaloniaPreview(
        DesignerSession session, AvaloniaPreviewRegistration registration, long buildId) =>
        _avaloniaPreviews.ContainsKey(session) && registration.BuildId == buildId
        && !IsDesignerBuildInvalidated(registration.ProjectPath, buildId);

    private sealed class PreviewAssemblyContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(assemblyPath);

        internal static (PreviewAssemblyContext Context, Assembly Assembly) Open(string path)
        {
            var context = new PreviewAssemblyContext(path);
            try
            {
                return (context, context.ReadAssembly(path));
            }
            catch
            {
                context.Unload();
                throw;
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Preview controls and the designer must share the same Avalonia type identity.
            if ((assemblyName.Name is "Avalonia" || assemblyName.Name?.StartsWith("Avalonia.", StringComparison.Ordinal) == true)
                && Default.Assemblies.FirstOrDefault(assembly => assembly.GetName().Name == assemblyName.Name) is { } shared)
                return shared;

            return _resolver.ResolveAssemblyToPath(assemblyName) is { } dependencyPath
                ? ReadAssembly(dependencyPath)
                : null;
        }

        private Assembly ReadAssembly(string path)
        {
            // Loading from bytes leaves the output writable by the next build on Windows.
            using var image = new MemoryStream(File.ReadAllBytes(path));
            return LoadFromStream(image);
        }
    }
}
