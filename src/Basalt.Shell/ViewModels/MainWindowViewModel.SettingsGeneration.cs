using System.Xml;
using System.Xml.Linq;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Func<Task>? BeforeSettingsPublicationForTests { get; set; }
    internal Action? BeforeSettingsFinalCommitForTests { get; set; }

    [Flags]
    private enum SettingsGenerationOutcome
    {
        None = 0,
        Refused = 1,
        PartialFailure = 2
    }

    private async Task<SettingsGenerationOutcome> RegenerateSavedVisualBasicSettingsAsync(
        EditorDocumentViewModel document, string path, string savedText)
    {
        if (!path.EndsWith(".settings", StringComparison.OrdinalIgnoreCase)) return SettingsGenerationOutcome.None;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            return await TryRegenerateSavedSettingsAsync(document, path, savedText, timeout.Token).ConfigureAwait(true)
                ? SettingsGenerationOutcome.None : SettingsGenerationOutcome.Refused;
        }
        catch (SettingsOutputPartialFailureException)
        {
            return SettingsGenerationOutcome.PartialFailure;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException or XmlException
            or OperationCanceledException)
        {
            return SettingsGenerationOutcome.Refused;
        }
    }

    private async Task<bool> TryRegenerateSavedSettingsAsync(
        EditorDocumentViewModel document, string path, string savedText, CancellationToken cancellationToken)
    {
        if (!OpenDocuments.Contains(document) || document.FilePath != path
            || document.Text != savedText || document.IsModified) return false;

        var synchronized = await SynchronizeRenameBuffersAsync(cancellationToken).ConfigureAwait(true);
        if (synchronized is not { } buffers || !buffers.IsCurrent()) return false;
        var openDocuments = OpenDocuments.Select(open =>
            new OpenDocumentSnapshot(open, open.FilePath, open.Text)).ToArray();
        bool AllOpenDocumentsCurrent() => OpenDocuments.Count == openDocuments.Length
            && openDocuments.All(snapshot => OpenDocuments.Contains(snapshot.Document)
                && snapshot.Document.FilePath == snapshot.Path && snapshot.Document.Text == snapshot.Text);

        var configuration = Configuration;
        var loadContext = _languageService.CurrentGlobalProperties;
        if (loadContext is null || loadContext.Configuration != configuration) return false;
        bool SameLoad() => ReferenceEquals(loadContext, _languageService.CurrentGlobalProperties);
        var solution = _languageService.CurrentSolution;
        if (solution is null || !SameLoad()) return false;
        var projects = await Task.Run(() => solution.Projects
            .Where(project => project.Language == LanguageNames.VisualBasic)
            .ToArray(), cancellationToken).ConfigureAwait(true);
        if (projects.Length == 0 || projects.Any(project => project.FilePath is null) || !buffers.IsCurrent()) return false;

        VisualBasicSettingsMetadataResult? owner = null;
        Project? owningProject = null;
        foreach (var project in projects)
        {
            var result = await Task.Run(() => VisualBasicSettingsMetadata.ResolveAsync(
                project.FilePath!, path, configuration, loadContext.Properties, cancellationToken), cancellationToken).ConfigureAwait(true);
            if (!buffers.IsCurrent() || !SameLoad()) return false;
            if (result.UnavailableReason == VisualBasicSettingsMetadataUnavailableReason.NotOwned) continue;
            if (result.Resolved is null || owner is not null) return false;

            owner = result;
            owningProject = project;
        }

        if (owner?.Resolved is not { } resolved || owningProject is null) return false;
        var projectContextMatches = await Task.Run(() => ProjectContextMatches(owningProject, resolved), cancellationToken).ConfigureAwait(true);
        if (!projectContextMatches || !buffers.IsCurrent() || !SameLoad()) return false;
        var openPaths = OpenDocuments.Select(open => open.FilePath).ToArray();
        var outputIsOpen = await Task.Run(() => OutputIsOpen(resolved.DesignerPath, openPaths), cancellationToken).ConfigureAwait(true);
        if (outputIsOpen || (resolved.AppConfigPath is { } configPath
            && await Task.Run(() => OutputIsOpen(configPath, openPaths), cancellationToken).ConfigureAwait(true))
            || !buffers.IsCurrent()) return false;

        var config = await Task.Run(() => ReadSettingsConfigAsync(resolved.AppConfigPath, cancellationToken), cancellationToken).ConfigureAwait(true);
        if (!buffers.IsCurrent()) return false;
        var output = await Task.Run(() => VisualBasicSettingsOutput.PrepareTransformedAsync(resolved.DesignerPath, original => original, cancellationToken), cancellationToken).ConfigureAwait(true);
        VisualBasicSettingsOutput? configOutput = null;
        if (config.HasSettingsSections && resolved.AppConfigPath is { } configurationPath)
        {
            var groupName = await Task.Run(() => VisualBasicSettingsDesigner.VerifiedGroupNameAsync(
                owningProject, resolved.DesignerPath, cancellationToken), cancellationToken).ConfigureAwait(true);
            if (groupName is null || !buffers.IsCurrent()) return false;
            var pair = await Task.Run(() => VisualBasicSettingsConfig.UpdatePair(
                savedText, output.OriginalText, config.Text!, groupName), cancellationToken).ConfigureAwait(true);
            var originalDesigner = output.OriginalText;
            output = await VisualBasicSettingsOutput.PrepareTransformedAsync(resolved.DesignerPath, original =>
                original == originalDesigner ? pair.DesignerText : throw new InvalidOperationException(), cancellationToken).ConfigureAwait(true);
            configOutput = await VisualBasicSettingsOutput.PrepareTransformedAsync(configurationPath, original =>
                original == config.Text ? pair.ConfigText : throw new InvalidOperationException(), cancellationToken).ConfigureAwait(true);
        }
        else
        {
            var originalDesigner = output.OriginalText;
            var updatedDesigner = await Task.Run(() => VisualBasicSettingsDesigner.Update(
                savedText, originalDesigner), cancellationToken).ConfigureAwait(true);
            output = await VisualBasicSettingsOutput.PrepareTransformedAsync(resolved.DesignerPath, original =>
                original == originalDesigner ? updatedDesigner : throw new InvalidOperationException(), cancellationToken).ConfigureAwait(true);
        }
        var outputs = configOutput is null ? new[] { output } : new[] { output, configOutput };
        var openSources = OpenDocuments.Select(open => new OpenSourceSnapshot(open.FilePath, open.Text, open.IsReadOnly)).ToArray();
        var closedSources = await Task.Run(() => CaptureCompileSourcesAsync(
            owningProject, resolved.CompilePaths, openSources, resolved.DesignerPath, savedText, cancellationToken), cancellationToken).ConfigureAwait(true);
        if (closedSources is null || !buffers.IsCurrent()) return false;
        var workspaceDesignerPath = await Task.Run(() => VisualBasicSettingsDesigner.SafeProjectDesignerPathAsync(
            owningProject, resolved.DesignerPath, output.OriginalText, savedText, cancellationToken), cancellationToken).ConfigureAwait(true);
        if (workspaceDesignerPath is null || !buffers.IsCurrent()) return false;

        if (BeforeSettingsPublicationForTests is { } beforePublication)
            await beforePublication().ConfigureAwait(true);

        bool OutputsAreOpen(IEnumerable<string> paths) => OutputIsOpen(resolved.DesignerPath, paths)
            || (resolved.AppConfigPath is { } configPath && OutputIsOpen(configPath, paths));

        async Task<bool> StillCurrent(CancellationToken cancellationToken)
        {
            var currentPaths = await Dispatcher.UIThread.InvokeAsync(() =>
                buffers.IsCurrent() && AllOpenDocumentsCurrent() && SameLoad() ? openDocuments.Select(open => open.Path).ToArray() : null);
            if (currentPaths is null || OutputsAreOpen(currentPaths)) return false;

            foreach (var project in projects)
            {
                if (project.Id == owningProject.Id)
                {
                    if (!await VisualBasicSettingsMetadata.RevalidateAsync(resolved.Provenance, cancellationToken).ConfigureAwait(false))
                        return false;
                }
                else
                {
                    var result = await VisualBasicSettingsMetadata.ResolveAsync(
                        project.FilePath!, path, configuration, loadContext.Properties, cancellationToken).ConfigureAwait(false);
                    if (result.UnavailableReason != VisualBasicSettingsMetadataUnavailableReason.NotOwned) return false;
                }
            }

            if (!string.Equals(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), savedText, StringComparison.Ordinal))
                return false;
            if (!await ConfigUnchangedAsync(resolved.AppConfigPath, config.Bytes, cancellationToken).ConfigureAwait(false))
                return false;
            foreach (var source in closedSources)
            {
                var currentBytes = await File.ReadAllBytesAsync(source.Path, cancellationToken).ConfigureAwait(false);
                if (!currentBytes.AsSpan().SequenceEqual(source.Bytes)) return false;
            }
            currentPaths = await Dispatcher.UIThread.InvokeAsync(() =>
                buffers.IsCurrent() && AllOpenDocumentsCurrent() && SameLoad() ? openDocuments.Select(open => open.Path).ToArray() : null);
            return currentPaths is not null && !OutputsAreOpen(currentPaths);
        }

        async Task<bool> Commit(Action publish, CancellationToken token) => await Dispatcher.UIThread.InvokeAsync(() =>
        {
            BeforeSettingsFinalCommitForTests?.Invoke();
            token.ThrowIfCancellationRequested();
            if (!buffers.IsCurrent() || !AllOpenDocumentsCurrent() || !SameLoad()) return false;

            // No await separates the last UI state check from the same-volume atomic move.
            publish();
            return true;
        });

        async Task<bool> RollbackCommit(Action restore) => await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!buffers.IsCurrent() || !AllOpenDocumentsCurrent() || !SameLoad()) return false;
            restore();
            return true;
        });

        var publication = await VisualBasicSettingsOutputBatch.PublishAsync(
            outputs, StillCurrent, cancellationToken, Commit, RollbackCommit).ConfigureAwait(true);
        if (publication.Status == SettingsOutputBatchStatus.PartialFailure)
            throw new SettingsOutputPartialFailureException(publication.UncertainPaths);
        if (publication.Status is not (SettingsOutputBatchStatus.Published or SettingsOutputBatchStatus.NoChanges))
            return false;
        if (!output.Changed) return buffers.IsCurrent();

        try
        {
            await _languageServiceReloadGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                if (!buffers.IsCurrent() || !SameLoad()) throw new InvalidOperationException();
                await _languageService.UpdateDocumentAsync(
                    workspaceDesignerPath, output.UpdatedText, cancellationToken).ConfigureAwait(true);
                if (!buffers.IsCurrent() || !SameLoad()) throw new InvalidOperationException();
            }
            finally
            {
                _languageServiceReloadGate.Release();
            }

            _ = RefreshDiagnosticsOfAsync(OpenDocuments.ToList());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppendOutput(Localizer.Get(StringKeys.SettingsDesignerRefreshRequired));
        }
        return true;
    }

    private static bool ProjectContextMatches(Project project, VisualBasicSettingsMetadataResolved resolved)
    {
        if (project.CompilationOptions is not VisualBasicCompilationOptions options
            || !string.Equals(options.RootNamespace, resolved.RootNamespace, StringComparison.Ordinal)) return false;

        var global = project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
        return global.TryGetValue("build_property.TargetFramework", out var framework)
            && string.Equals(framework, resolved.TargetFramework, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<ClosedSourceSnapshot>?> CaptureCompileSourcesAsync(
        Project project, IEnumerable<string> compilePaths, IReadOnlyList<OpenSourceSnapshot> openSources,
        string designerPath, string settingsXml, CancellationToken cancellationToken)
    {
        var canonicalDesignerPath = PathIdentity.Canonical(designerPath);
        var documents = project.Documents.Where(document => document.FilePath is not null)
            .GroupBy(document => PathIdentity.Canonical(document.FilePath!), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var buffers = openSources.GroupBy(source => PathIdentity.Canonical(source.Path), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var closed = new List<ClosedSourceSnapshot>();
        foreach (var path in compilePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(path) || !documents.TryGetValue(path, out var matches) || matches.Length != 1) return null;

            var text = (await matches[0].GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
            // The designer has its own stricter structural and inactive-branch validation.
            if (path != canonicalDesignerPath && !VisualBasicSettingsDesigner.ConditionalSourceIsSafe(text, settingsXml)) return null;
            if (buffers.TryGetValue(path, out var open))
            {
                if (open.Length != 1 || open[0].IsReadOnly || open[0].Text != text) return null;
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            using var stream = new MemoryStream(bytes, writable: false);
            if (SourceText.From(stream).ToString() != text) return null;
            closed.Add(new ClosedSourceSnapshot(path, bytes));
        }

        // Design-time builds can add SDK-owned assembly metadata after item evaluation.
        // Any other extra document might be stale user code and must not inform this decision.
        foreach (var (path, matches) in documents)
        {
            if (seen.Contains(path)) continue;
            if (matches.Length != 1 || !IsKnownSdkGeneratedDocument(project, path)) return null;

            var text = (await matches[0].GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
            if (!VisualBasicSettingsDesigner.ConditionalSourceIsSafe(text, settingsXml)) return null;
            if (buffers.TryGetValue(path, out var open))
            {
                if (open.Length != 1 || open[0].IsReadOnly || open[0].Text != text) return null;
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            using var stream = new MemoryStream(bytes, writable: false);
            if (SourceText.From(stream).ToString() != text) return null;
            closed.Add(new ClosedSourceSnapshot(path, bytes));
        }

        return closed;
    }

    private static bool IsKnownSdkGeneratedDocument(Project project, string path)
    {
        if (project.FilePath is null) return false;
        var directory = Path.GetDirectoryName(PathIdentity.Canonical(project.FilePath));
        if (directory is null) return false;

        var intermediate = PathIdentity.Canonical(Path.Combine(directory, "obj"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(intermediate, StringComparison.Ordinal)) return false;

        var name = Path.GetFileName(path);
        return name == project.Name + ".AssemblyInfo.vb"
            || (name.StartsWith(".NETCoreApp,Version=", StringComparison.Ordinal)
                && name.EndsWith(".AssemblyAttributes.vb", StringComparison.Ordinal));
    }

    private static bool OutputIsOpen(string designerPath, IEnumerable<string> openPaths)
    {
        var target = PathIdentity.Canonical(designerPath);
        return openPaths.Any(path => string.Equals(PathIdentity.Canonical(path), target, StringComparison.Ordinal));
    }

    private static async Task<(bool HasSettingsSections, byte[]? Bytes, string? Text)> ReadSettingsConfigAsync(
        string? path, CancellationToken cancellationToken)
    {
        if (path is null) return (false, null, null);

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var config = XDocument.Load(reader);
        if (config.Root?.Name != "configuration") throw new InvalidDataException();
        var hasSettingsSections = config.Root.Elements().Any(element =>
            element.Name.LocalName is "applicationSettings" or "userSettings");
        using var textStream = new MemoryStream(bytes, writable: false);
        using var textReader = new StreamReader(textStream, detectEncodingFromByteOrderMarks: true);
        return (hasSettingsSections, bytes, await textReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<bool> ConfigUnchangedAsync(string? path, byte[]? expected, CancellationToken cancellationToken)
    {
        if (path is null) return expected is null;
        if (expected is null) return false;
        var current = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return current.AsSpan().SequenceEqual(expected);
    }

    private sealed record OpenSourceSnapshot(string Path, string Text, bool IsReadOnly);
    private sealed record OpenDocumentSnapshot(EditorDocumentViewModel Document, string Path, string Text);
    private sealed record ClosedSourceSnapshot(string Path, byte[] Bytes);
}
