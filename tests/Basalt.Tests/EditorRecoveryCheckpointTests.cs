using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Tests;

public sealed class EditorRecoveryCheckpointTests
{
    [AvaloniaFact]
    public async Task AvaloniaDesignerKeepsRecoveryActiveUntilTheTabCloses()
    {
        var root = Directory.CreateTempSubdirectory("basalt-designer-recovery-");
        try
        {
            var source = Path.Combine(root.FullName, "Probe.axaml");
            const string original = """
                <UserControl xmlns="https://github.com/avaloniaui">
                  <TextBlock Text="Before" />
                </UserControl>
                """;
            await File.WriteAllTextAsync(source, original);
            using var model = new MainWindowViewModel { EditorRecoveryDirectory = Path.Combine(root.FullName, "recovery") };
            await model.OpenFileAsync(source, inDesigner: true);
            var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            var checkpoint = Assert.IsType<EditorRecoveryCheckpoint>(document.RecoveryCheckpoint);
            var designer = Assert.IsType<Basalt.Designer.DesignerSession>(model.ActiveDesigner);
            designer.Select(Assert.Single(designer.Document.Root.Elements()));
            designer.SetProperty("Text", "Recovered");
            await checkpoint.PendingWrite;

            var recovery = Assert.Single(Directory.EnumerateFiles(model.EditorRecoveryDirectory!, "*.json"));
            var revision = JsonSerializer.Deserialize<EditorRecoveryCheckpoint.Revision>(await File.ReadAllTextAsync(recovery));
            Assert.NotNull(revision);
            Assert.True(revision.OpenInDesigner);
            Assert.Contains("Recovered", revision.Text);
            Assert.Equal(document.Text, revision.Text);
            Assert.Equal(original, await File.ReadAllTextAsync(source));

            model.CloseDocument(document);
            await checkpoint.PendingWrite;
            Assert.False(File.Exists(recovery));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestorePreservesTheCheckpointWhenTheSourceChangesAsItsTabOpens(bool sourceRemoved)
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-restore-race-");
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            var checkpointPath = Path.Combine(root.FullName, $"{Guid.NewGuid():N}.json");
            var revision = new EditorRecoveryCheckpoint.Revision(source, "original", "unsaved", false, null, null);
            await File.WriteAllTextAsync(source, revision.Baseline);
            await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(revision));
            var candidate = Assert.Single(EditorRecoveryCheckpoint.FindRecoverable(root.FullName));

            using var model = new MainWindowViewModel();
            const string externalEdit = "external edit during open";
            model.Opened += (_, _) =>
            {
                if (sourceRemoved)
                    File.Delete(source);
                else
                    File.WriteAllText(source, externalEdit);
            };

            if (sourceRemoved)
                await Assert.ThrowsAsync<FileNotFoundException>(() => model.TryRestoreEditorRevisionAsync(candidate));
            else
                Assert.False(await model.TryRestoreEditorRevisionAsync(candidate));
            var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            Assert.Equal(revision.Baseline, document.Text);
            Assert.False(document.IsModified);

            if (sourceRemoved)
                Assert.False(File.Exists(source));
            else
                Assert.Equal(externalEdit, await File.ReadAllTextAsync(source));

            var claim = Assert.IsType<EditorRecoveryCheckpoint>(EditorRecoveryCheckpoint.TryClaim(candidate));
            claim.ReleaseClaim();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task UnavailableRecoveryStorageIsReportedOnceAndRetriesOnTheNextEdit()
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-unavailable-");
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            var recovery = Path.Combine(root.FullName, "recovery");
            await File.WriteAllTextAsync(source, "original");
            await File.WriteAllTextAsync(recovery, "occupies the directory path");

            using var model = new MainWindowViewModel { EditorRecoveryDirectory = recovery };
            await model.OpenFileAsync(source);
            var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            var checkpoint = Assert.IsType<EditorRecoveryCheckpoint>(document.RecoveryCheckpoint);
            const string warning = "Recovery copy could not be saved for Module1.vb.";

            document.Text = "first edit";
            await checkpoint.PendingWrite;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Contains(model.BuildOutput, line => line.StartsWith(warning, StringComparison.Ordinal));

            document.Text = "second edit";
            await checkpoint.PendingWrite;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Single(model.BuildOutput, line => line.StartsWith(warning, StringComparison.Ordinal));
            Assert.Equal("original", await File.ReadAllTextAsync(source));

            await document.SaveAsync();
            await checkpoint.PendingWrite;
            Assert.Equal("second edit", await File.ReadAllTextAsync(source));

            File.Delete(recovery);
            document.Text = "edit after recovery storage becomes available";
            await checkpoint.PendingWrite;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Contains("Recovery copy saved for Module1.vb.", model.BuildOutput);
            var recoveredPath = Assert.Single(Directory.EnumerateFiles(recovery, "*.json"));
            var revision = JsonSerializer.Deserialize<EditorRecoveryCheckpoint.Revision>(
                await File.ReadAllTextAsync(recoveredPath));
            Assert.Equal(document.Text, revision?.Text);

            await document.SaveAsync();
            await checkpoint.PendingWrite;
            Assert.Equal(document.Text, await File.ReadAllTextAsync(source));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DesignerBackupRecoveryBlocksTheWorkspaceUntilTheDialogCloses(
        bool withEditorCheckpoint, bool incompleteJournal)
    {
        var root = Directory.CreateTempSubdirectory("basalt-designer-startup-");
        var previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(root.FullName, "settings.json"));
        try
        {
            var destination = PathIdentity.Canonical(Path.Combine(root.FullName, "Form1.Designer.vb"));
            var backup = Path.Combine(Path.GetDirectoryName(destination)!, $".basalt-resource-{Guid.NewGuid():N}.bak");
            await File.WriteAllTextAsync(destination, "published");
            await File.WriteAllTextAsync(backup, "original");
            var recoveryDirectory = Path.Combine(root.FullName, "editor-recovery");
            var journal = new DesignerSaveJournal(recoveryDirectory);
            journal.Record(new DesignerSaveJournal.Backup(destination, backup,
                DesignerSaveJournal.Digest("original"u8.ToArray()), DesignerSaveJournal.Digest("published"u8.ToArray())));
            journal.Close(keep: true);

            if (incompleteJournal)
            {
                var journalPath = Assert.Single(Directory.GetFiles(recoveryDirectory, "*.designer-save.jsonl"));
                await File.AppendAllTextAsync(journalPath, "\"published\"");
            }

            if (withEditorCheckpoint)
            {
                var source = Path.Combine(root.FullName, "Module1.vb");
                await File.WriteAllTextAsync(source, "original");
                var revision = new EditorRecoveryCheckpoint.Revision(source, "original", "unsaved", false, null, null);
                var checkpoint = Path.Combine(recoveryDirectory, $"{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(checkpoint, JsonSerializer.Serialize(revision));
            }

            var window = new MainWindow();
            try
            {
                window.Show();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (window.OwnedWindows.Count == 0)
                    await Task.Delay(20, timeout.Token);

                var owner = Assert.Single(window.OwnedWindows);
                Assert.True(owner.IsDialog);
                var dialog = owner;
                Button? openBackups = null;
                if (withEditorCheckpoint)
                {
                    openBackups = Assert.Single(owner.GetVisualDescendants().OfType<Button>(),
                        candidate => candidate.Name == "OpenDesignerBackupRecovery");
                    openBackups.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    dialog = Assert.Single(owner.OwnedWindows);
                }

                Assert.True(dialog.IsDialog);
                var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    candidate => candidate.Name == "RestoreDesignerBackupGroup");
                var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);

                if (incompleteJournal)
                {
                    Assert.False(command.CanExecute(null));
                    var paths = Assert.Single(dialog.GetVisualDescendants().OfType<SelectableTextBlock>());
                    Assert.Contains(backup, paths.Text, StringComparison.Ordinal);
                    Assert.Equal("published", await File.ReadAllTextAsync(destination));
                    Assert.Equal("original", await File.ReadAllTextAsync(backup));
                }
                else
                {
                    await command.ExecuteAsync(null);
                    Assert.Equal("original", await File.ReadAllTextAsync(destination));
                }

                dialog.Close();
                if (openBackups is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Assert.False(openBackups.IsVisible),
                        DispatcherPriority.Background);
                    owner.Close();
                }
                Assert.Empty(window.OwnedWindows);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", previousSettings);
            root.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task RecoveryWindowExportsConflictsAndRestoresAnUnchangedSource()
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-startup-");
        var previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(root.FullName, "settings.json"));
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            await File.WriteAllTextAsync(source, "external edit");
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "editor-recovery"));
            var checkpoint = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.json");
            var revision = new EditorRecoveryCheckpoint.Revision(source, "original", "unsaved", false, null, null);
            await File.WriteAllTextAsync(checkpoint, JsonSerializer.Serialize(revision));
            var cleanSource = Path.Combine(root.FullName, "Module2.vb");
            await File.WriteAllTextAsync(cleanSource, "original");
            var cleanCheckpoint = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(cleanCheckpoint, JsonSerializer.Serialize(revision with { FilePath = cleanSource }));

            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
                window.Show();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (window.OwnedWindows.Count == 0)
                    await Task.Delay(20, timeout.Token);

                var dialog = Assert.Single(window.OwnedWindows);
                var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
                var entries = Assert.IsAssignableFrom<IEnumerable<string>>(list.ItemsSource).ToList();
                list.SelectedIndex = entries.FindIndex(entry => entry.StartsWith(source, StringComparison.Ordinal));
                var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    candidate => candidate.Name == "ExportEditorRecoveryCopy");
                var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);

                window.PickDocumentCopyPathForTests = _ => Task.FromResult<string?>(source);
                await command.ExecuteAsync(null);
                Assert.Equal("external edit", await File.ReadAllTextAsync(source));

                var exported = Path.Combine(root.FullName, "Recovered.vb");
                window.PickDocumentCopyPathForTests = _ => Task.FromResult<string?>(exported);
                await command.ExecuteAsync(null);

                Assert.Contains(viewModel.BuildOutput, line =>
                    line.Contains("original changed or could not be read", StringComparison.Ordinal));
                Assert.Equal("external edit", await File.ReadAllTextAsync(source));
                Assert.Equal("unsaved", await File.ReadAllTextAsync(exported));
                Assert.True(File.Exists(checkpoint));

                var compareButton = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    candidate => candidate.Name == "CompareEditorRecovery");
                var compare = Assert.IsAssignableFrom<IAsyncRelayCommand>(compareButton.Command);
                await File.WriteAllTextAsync(source, "more recent disk text");
                await AssertRecoveryDiffAsync(dialog, compare, "disk to recovered text", "more recent disk text");
                Assert.Equal("more recent disk text", await File.ReadAllTextAsync(source));

                File.Delete(source);
                await AssertRecoveryDiffAsync(dialog, compare, "saved baseline to recovered text", "original");
                Assert.False(File.Exists(source));

                var restoreButton = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    candidate => candidate.Name == "RestoreEditorRecovery");
                var restore = Assert.IsAssignableFrom<IAsyncRelayCommand>(restoreButton.Command);
                Assert.False(restore.CanExecute(null));
                list.SelectedIndex = entries.IndexOf(cleanSource);
                Assert.True(restore.CanExecute(null));

                await File.WriteAllTextAsync(cleanSource, "late external edit");
                await restore.ExecuteAsync(null);
                Assert.Null(viewModel.ActiveDocument);
                Assert.Equal("late external edit", await File.ReadAllTextAsync(cleanSource));

                await File.WriteAllTextAsync(cleanSource, "original");
                await viewModel.OpenFileAsync(cleanSource);
                var existing = Assert.IsType<EditorDocumentViewModel>(viewModel.ActiveDocument);
                existing.Text = "new unsaved work";
                await restore.ExecuteAsync(null);
                Assert.Equal("new unsaved work", existing.Text);
                existing.Text = "original";

                await restore.ExecuteAsync(null);
                var restored = Assert.IsType<EditorDocumentViewModel>(viewModel.ActiveDocument);
                Assert.Same(existing, restored);
                Assert.Equal(cleanSource, restored.FilePath);
                Assert.Equal("unsaved", restored.Text);
                Assert.True(restored.IsModified);
                Assert.Equal("original", await File.ReadAllTextAsync(cleanSource));

                await restored.SaveAsync();
                await restored.RecoveryCheckpoint!.PendingWrite;
                Assert.Equal("unsaved", await File.ReadAllTextAsync(cleanSource));
                Assert.False(File.Exists(cleanCheckpoint));
                Assert.False(File.Exists(cleanCheckpoint + ".lock"));
                Assert.True(File.Exists(checkpoint));

                restored.Text = "subsequent edit";
                await restored.RecoveryCheckpoint.PendingWrite;
                var nextCheckpoint = Assert.Single(Directory.EnumerateFiles(directory.FullName, "*.json"),
                    path => path != checkpoint);
                Assert.NotEqual(cleanCheckpoint, nextCheckpoint);
                restored.Text = "unsaved";
                await restored.RecoveryCheckpoint.PendingWrite;

                await File.WriteAllTextAsync(source, "source after recovery");
                list.SelectedIndex = entries.FindIndex(entry => entry.StartsWith(source, StringComparison.Ordinal));
                var discardButton = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    candidate => candidate.Name == "DiscardEditorRecovery");
                var discard = Assert.IsAssignableFrom<IAsyncRelayCommand>(discardButton.Command);
                await AnswerRecoveryDiscardAsync(dialog, discard, "Cancel");
                Assert.True(File.Exists(checkpoint));

                await AnswerRecoveryDiscardAsync(dialog, discard, "Delete");
                Assert.False(File.Exists(checkpoint));
                Assert.False(File.Exists(checkpoint + ".lock"));
                Assert.Equal("source after recovery", await File.ReadAllTextAsync(source));
                dialog.Close();
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", previousSettings);
            root.Delete(recursive: true);
        }
    }

    private static async Task AnswerRecoveryDiscardAsync(Window owner, IAsyncRelayCommand discard, string answer)
    {
        var pending = discard.ExecuteAsync(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (owner.OwnedWindows.Count == 0)
            await Task.Delay(20, timeout.Token);

        var confirmation = Assert.Single(owner.OwnedWindows);
        var button = Assert.Single(confirmation.GetVisualDescendants().OfType<Button>(),
            candidate => Equals(candidate.Content, answer));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await pending;
    }

    private static async Task AssertRecoveryDiffAsync(Window owner, IAsyncRelayCommand compare,
        string titlePart, string removedText)
    {
        var comparison = compare.ExecuteAsync(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (owner.OwnedWindows.Count == 0)
            await Task.Delay(20, timeout.Token);

        var dialog = Assert.Single(owner.OwnedWindows);
        try
        {
            Assert.Contains(titlePart, dialog.Title);
            var diff = Assert.Single(dialog.GetVisualDescendants().OfType<DiffView>());
            Assert.Contains(diff.Lines, line => line.Kind == DiffLineKind.Removed && line.Text == "-" + removedText);
            Assert.Contains(diff.Lines, line => line.Kind == DiffLineKind.Added && line.Text == "+unsaved");
        }
        finally
        {
            dialog.Close();
            await comparison;
        }
    }

    [Fact]
    public async Task AClaimExcludesAnotherRestorerAndRejectsAnOutdatedSnapshot()
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-claim-");
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            var checkpointPath = Path.Combine(root.FullName, $"{Guid.NewGuid():N}.json");
            var revision = new EditorRecoveryCheckpoint.Revision(source, "original", "unsaved", false, null, null);
            await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(revision));
            var candidate = Assert.Single(EditorRecoveryCheckpoint.FindRecoverable(root.FullName));
            var claim = Assert.IsType<EditorRecoveryCheckpoint>(EditorRecoveryCheckpoint.TryClaim(candidate));
            try
            {
                Assert.Null(EditorRecoveryCheckpoint.TryClaim(candidate));
            }
            finally
            {
                claim.ReleaseClaim();
            }

            var newerRevision = revision with { Text = "newer unsaved text" };
            await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(newerRevision));
            Assert.Null(EditorRecoveryCheckpoint.TryClaim(candidate));
            Assert.False(EditorRecoveryCheckpoint.TryDiscard(candidate));
            Assert.Equal(newerRevision, Assert.Single(EditorRecoveryCheckpoint.FindRecoverable(root.FullName)).Revision);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EditPersistsPrivatelyAndSaveClearsTheCheckpoint()
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-recovery-");
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            var directory = Path.Combine(root.FullName, "recovery");
            await File.WriteAllTextAsync(source, "original");

            var recovery = new EditorRecoveryCheckpoint(directory);
            var document = new EditorDocumentViewModel(source, "original")
            {
                HasDiskBaseline = true,
                RecoveryCheckpoint = recovery,
            };

            document.Text = "first edit";
            document.Text = "latest edit";
            await recovery.PendingWrite;

            var checkpoint = Assert.Single(Directory.GetFiles(directory));
            var revision = JsonSerializer.Deserialize<EditorRecoveryCheckpoint.Revision>(
                await File.ReadAllTextAsync(checkpoint));
            Assert.NotNull(revision);
            Assert.Equal(source, revision.FilePath);
            Assert.Equal("original", revision.Baseline);
            Assert.Equal("latest edit", revision.Text);
            Assert.Empty(EditorRecoveryCheckpoint.FindRecoverable(directory));
            Assert.Equal("original", await File.ReadAllTextAsync(source));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(checkpoint));

            await document.SaveAsync();
            await recovery.PendingWrite;

            Assert.Empty(Directory.GetFiles(directory));
            Assert.Equal("latest edit", await File.ReadAllTextAsync(source));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DiscoveryDistinguishesARecycledOwnerAndAnExternalEdit()
    {
        var root = Directory.CreateTempSubdirectory("basalt-editor-discovery-");
        try
        {
            var source = Path.Combine(root.FullName, "Module1.vb");
            await File.WriteAllTextAsync(source, "original");

            var checkpoint = Path.Combine(root.FullName, $"{Guid.NewGuid():N}.json");
            var revision = new EditorRecoveryCheckpoint.Revision(
                source, "original", "unsaved", false, null, null, Environment.ProcessId, DateTime.UnixEpoch);
            await File.WriteAllTextAsync(checkpoint, JsonSerializer.Serialize(revision));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, $"{Guid.NewGuid():N}.json"), "{");

            var candidate = Assert.Single(EditorRecoveryCheckpoint.FindRecoverable(root.FullName));
            Assert.True(candidate.DiskMatchesBaseline);
            Assert.Equal(checkpoint, candidate.CheckpointPath);
            Assert.Equal("unsaved", candidate.Revision.Text);

            await File.WriteAllTextAsync(source, revision.Text, new UTF8Encoding(true));
            Assert.Empty(EditorRecoveryCheckpoint.FindRecoverable(root.FullName));
            Assert.True(File.Exists(checkpoint));

            await File.WriteAllTextAsync(source, "external edit");

            candidate = Assert.Single(EditorRecoveryCheckpoint.FindRecoverable(root.FullName));
            Assert.False(candidate.DiskMatchesBaseline);
            Assert.Equal("external edit", await File.ReadAllTextAsync(source));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
