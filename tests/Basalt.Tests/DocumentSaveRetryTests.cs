using System.Text;
using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// Saving a file another program holds open for a moment.
/// </summary>
/// <remarks>
/// Found as a flaky designer test: saving a file written a second earlier
/// failed with "being used by another process", the signature of an
/// antivirus or indexer reading the new file. A user saving hits the same.
/// </remarks>
public sealed class DocumentSaveRetryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-save-retry-").FullName;

    public void Dispose() => ScratchFolder.Delete(_root);

    [AvaloniaFact]
    public async Task CompareWithDiskShowsBothVersionsAndPreservesTheEditedBuffer()
    {
        var path = Path.Combine(_root, "Source.vb");
        const string external = "Module External\nEnd Module\n";
        const string edited = "Module Edited\nEnd Module\n";
        await File.WriteAllTextAsync(path, "Module Original\nEnd Module\n");

        using var host = new TestWindow();
        var model = (MainWindowViewModel)host.Window.DataContext!;
        await model.OpenFileAsync(path);
        var document = Assert.Single(model.OpenDocuments);
        document.Text = edited;
        await File.WriteAllTextAsync(path, external);

        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuFile), "Compare with Disk…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (host.Window.OwnedWindows.Count == 0 && !timeout.IsCancellationRequested)
            await host.SettleAsync(1);

        var dialog = Assert.Single(host.Window.OwnedWindows);
        try
        {
            var scroller = Assert.IsType<Avalonia.Controls.ScrollViewer>(dialog.Content);
            var diff = Assert.IsType<Basalt.Shell.Controls.DiffView>(scroller.Content);
            Assert.Contains(diff.Lines, line =>
                line.Kind == Basalt.Shell.Controls.DiffLineKind.Removed && line.Text.Contains("Module External"));
            Assert.Contains(diff.Lines, line =>
                line.Kind == Basalt.Shell.Controls.DiffLineKind.Added && line.Text.Contains("Module Edited"));
            Assert.Equal(external, await File.ReadAllTextAsync(path));
            Assert.Equal(edited, document.Text);
            Assert.True(document.IsModified);
            Assert.Same(document, model.ActiveDocument);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task SaveACopyPreservesTheEditedBufferAndExternalFile()
    {
        var path = Path.Combine(_root, "Source.vb");
        var copyPath = Path.Combine(_root, "Recovered.vb");
        const string original = "Module Original\nEnd Module\n";
        const string external = "Module External\nEnd Module\n";
        const string updated = "Module Updated\nEnd Module\n";
        await File.WriteAllTextAsync(path, original);
        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        model.FormatOnSave = false;
        await model.OpenFileAsync(path);
        var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
        document.Text = updated;
        await File.WriteAllTextAsync(path, external);
        await model.SaveCommand.ExecuteAsync(null);

        host.Window.PickDocumentCopyPathForTests = selected =>
        {
            Assert.Same(document, selected);
            return Task.FromResult<string?>(copyPath);
        };
        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuFile), Localizer.Get(StringKeys.MenuFileSaveCopy));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!File.Exists(copyPath) && !timeout.IsCancellationRequested)
            await host.SettleAsync(1);

        Assert.Equal(updated, await File.ReadAllTextAsync(copyPath));
        Assert.Equal(external, await File.ReadAllTextAsync(path));
        Assert.Equal(path, document.FilePath);
        Assert.True(document.IsModified);
        Assert.Same(document, model.ActiveDocument);
    }

    [Fact]
    public async Task SaveACopyRefusesTheOriginalPathEvenWhenItIsMissing()
    {
        var path = Path.Combine(_root, "Missing.vb");
        var document = new EditorDocumentViewModel(path, "old") { Text = "unsaved" };

        await Assert.ThrowsAsync<IOException>(() => document.WriteCopyAsync(path));

        Assert.False(File.Exists(path));
        Assert.True(document.IsModified);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveACopyDoesNotReplaceAnExistingDestination(bool createdDuringSave)
    {
        var source = Path.Combine(_root, "Source.vb");
        var destination = Path.Combine(_root, "Existing.vb");
        var document = new EditorDocumentViewModel(source, "old") { Text = "unsaved" };
        if (createdDuringSave)
            document.BeforeSavePublishForTests = () => File.WriteAllTextAsync(destination, "external");
        else
            await File.WriteAllTextAsync(destination, "external");

        await Assert.ThrowsAsync<IOException>(() => document.WriteCopyAsync(destination));

        Assert.Equal("external", await File.ReadAllTextAsync(destination));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(_root)));
        Assert.True(document.IsModified);
    }

    [Fact]
    public async Task SavingACopyKeepsStagedAndPublishedTextPrivateOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes require Unix.");
            return;
        }

        var source = Path.Combine(_root, "Source.vb");
        var destination = Path.Combine(_root, "Recovered.vb");
        const UnixFileMode expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var document = new EditorDocumentViewModel(source, "original") { Text = "unsaved" };
        document.BeforeSavePublishForTests = () =>
        {
            var stagedPath = Assert.Single(Directory.GetFiles(_root, ".basalt-save-*.tmp"));
            Assert.Equal(expectedMode, File.GetUnixFileMode(stagedPath));
            return Task.CompletedTask;
        };

        await document.WriteCopyAsync(destination);

        Assert.Equal(expectedMode, File.GetUnixFileMode(destination));
        Assert.Equal("unsaved", await File.ReadAllTextAsync(destination));
    }

    [Fact]
    public async Task CancellingBeforePublicationLeavesTheOriginalFileAndDirtyBuffer()
    {
        var path = Path.Combine(_root, "Interrupted.vb");
        const string original = "Module Original\nEnd Module\n";
        const string updated = "Module Updated\nEnd Module\n";
        await File.WriteAllTextAsync(path, original);
        using var cancellation = new CancellationTokenSource();
        var document = new EditorDocumentViewModel(path, original) { Text = updated };
        var notifications = 0;
        document.Saved += (_, _) => notifications++;
        document.BeforeSavePublishForTests = async () =>
        {
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            if (!OperatingSystem.IsWindows())
            {
                var staged = Assert.Single(Directory.GetFiles(_root, ".basalt-save-*.tmp"));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(staged));
            }

            cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => document.SaveAsync(cancellation.Token));

        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.True(document.IsModified);
        Assert.Equal(updated, document.Text);
        Assert.Equal(0, notifications);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_root)));

        document.BeforeSavePublishForTests = null;
        await document.SaveAsync();
        Assert.Equal(updated, await File.ReadAllTextAsync(path));
        Assert.Equal(1, notifications);
        Assert.False(document.IsModified);
    }

    [Fact]
    public async Task SavingPreservesAnExternalRewriteWithTheSameSizeAndTimestamp()
    {
        var path = Path.Combine(_root, "External.vb");
        const string original = "Module Alpha\nEnd Module\n";
        const string external = "Module Bravo\nEnd Module\n";
        const string updated = "Module Delta\nEnd Module\n";
        await File.WriteAllTextAsync(path, original);
        var originalTimestamp = File.GetLastWriteTimeUtc(path);
        var document = new EditorDocumentViewModel(path, original) { Text = updated };
        var notifications = 0;
        document.Saved += (_, _) => notifications++;
        document.BeforeSavePublishForTests = async () =>
        {
            await File.WriteAllTextAsync(path, external);
            File.SetLastWriteTimeUtc(path, originalTimestamp);
        };

        await Assert.ThrowsAsync<IOException>(() => document.SaveAsync());

        Assert.Equal(external, await File.ReadAllTextAsync(path));
        Assert.Equal(updated, document.Text);
        Assert.True(document.IsModified);
        Assert.Equal(0, notifications);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_root)));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveCommandPreservesExternalChangesMadeBeforeSaving(bool removeFile)
    {
        var path = Path.Combine(_root, "OpenDocument.vb");
        const string original = "Module Original\nEnd Module\n";
        const string external = "Module External\nEnd Module\n";
        const string updated = "Module Updated\nEnd Module\n";
        await File.WriteAllTextAsync(path, original);
        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        model.FormatOnSave = false;
        await model.OpenFileAsync(path);
        var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
        document.Text = updated;
        if (removeFile)
            File.Delete(path);
        else
            await File.WriteAllTextAsync(path, external);

        await model.SaveCommand.ExecuteAsync(null);

        if (removeFile)
            Assert.False(File.Exists(path));
        else
            Assert.Equal(external, await File.ReadAllTextAsync(path));
        Assert.True(document.IsModified);
        Assert.Equal(updated, document.Text);
        Assert.Contains(PathIdentity.Canonical(path), model.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OverlappingSavesPublishInOrder()
    {
        var path = Path.Combine(_root, "Overlapping.vb");
        await File.WriteAllTextAsync(path, "old");
        var document = new EditorDocumentViewModel(path, "old") { Text = "first" };
        var firstStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new List<string>();
        document.Saved += (_, _) => published.Add(File.ReadAllText(path));
        document.BeforeSavePublishForTests = async () =>
        {
            if (firstStaged.TrySetResult())
                await releaseFirst.Task;
        };

        var firstSave = document.SaveAsync();
        try
        {
            await firstStaged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            document.Text = "second";
            var secondSave = document.SaveAsync();
            Assert.False(secondSave.IsCompleted);

            releaseFirst.SetResult();
            await Task.WhenAll(firstSave, secondSave);
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        Assert.Equal(["first", "second"], published);
        Assert.Equal("second", await File.ReadAllTextAsync(path));
        Assert.False(document.IsModified);
    }

    [Fact]
    public async Task SavingThroughASymbolicLinkPreservesTheLinkAndTargetPermissions()
    {
        if (OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "Target.vb");
        var link = Path.Combine(_root, "Link.vb");
        await File.WriteAllTextAsync(target, "before");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(target, mode);
        File.CreateSymbolicLink(link, Path.GetFileName(target));
        var document = new EditorDocumentViewModel(link, "before") { Text = "after" };

        await document.SaveAsync();

        Assert.Equal(Path.GetFileName(target), new FileInfo(link).LinkTarget);
        Assert.Equal(mode, File.GetUnixFileMode(target));
        Assert.Equal("after", await File.ReadAllTextAsync(target));
    }

    [Theory]
    [InlineData(65001, false)]
    [InlineData(65001, true)]
    [InlineData(1200, true)]
    [InlineData(1201, true)]
    [InlineData(12000, true)]
    [InlineData(12001, true)]
    public async Task SavingPreservesTheExistingUnicodeEncodingAndByteOrderMark(int codePage, bool hasPreamble)
    {
        var encoding = hasPreamble
            ? Encoding.GetEncoding(codePage)
            : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(_root, "Imported.Designer.vb");
        const string original = "' Descrizione\r\n";
        const string updated = "' È già pronto — 東京\r\n";
        await File.WriteAllBytesAsync(path, [.. encoding.GetPreamble(), .. encoding.GetBytes(original)]);
        var document = new EditorDocumentViewModel(path, original) { Text = updated };

        await document.SaveAsync();

        var expected = encoding.GetPreamble().Concat(encoding.GetBytes(updated)).ToArray();
        Assert.Equal(expected, await File.ReadAllBytesAsync(path));
        Assert.False(document.IsModified);
    }

    [Fact]
    public async Task ASaveWaitsForAFileHeldOpenForAMoment()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Sharing violations are a Windows file-system behaviour.");

        var path = Path.Combine(_root, "Held.vb");
        await File.WriteAllTextAsync(path, "old");
        var document = new EditorDocumentViewModel(path, "old") { Text = "new" };

        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(150);
            await held.DisposeAsync();
        });

        await document.SaveAsync();
        await release;

        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.False(document.IsModified);
    }

    [Fact]
    public async Task AFileHeldOpenForGoodStillFailsTheSave()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Sharing violations are a Windows file-system behaviour.");

        var path = Path.Combine(_root, "Locked.vb");
        await File.WriteAllTextAsync(path, "old");
        var document = new EditorDocumentViewModel(path, "old") { Text = "new" };

        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => document.SaveAsync());

        Assert.True(document.IsModified);
    }
}
