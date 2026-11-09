using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class VisualBasicSettingsOutputBatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-settings-batch-").FullName;
    private string First => Path.Combine(_root, "one", "designer.vb");
    private string Second => Path.Combine(_root, "two", "app.config");

    [Fact]
    public async Task PublishesBothFilesInDifferentDirectoriesPreservingEncodingAndMode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(First, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var mode = OperatingSystem.IsWindows() ? (UnixFileMode?)null : File.GetUnixFileMode(First);
        var outputs = await PrepareAsync();
        var result = await PublishAsync(outputs);
        Assert.Equal(SettingsOutputBatchStatus.Published, result.Status);
        Assert.Equal("first-new", await File.ReadAllTextAsync(First));
        Assert.Equal("second-new", await File.ReadAllTextAsync(Second));
        Assert.True((await File.ReadAllBytesAsync(Second)).AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }));
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(First));
        AssertNoStages();
    }

    [Fact]
    public async Task UnixStagingDirectoriesArePrivateBeforePublication()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            null, null, (index, action) =>
            {
                var target = index == 0 ? First : Second;
                var directory = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(target)!, ".basalt-settings-*"));
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                        File.GetUnixFileMode(directory));
                action();
            });
        Assert.Equal(SettingsOutputBatchStatus.Published, result.Status);
        AssertNoStages();
    }

    [Fact]
    public async Task WindowsRefusesChangedOutputsWithoutCreatingStagesOrInvokingCallbacks()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows-only publication refusal.");
        await CreateFilesAsync();
        var beforeFirst = await File.ReadAllBytesAsync(First);
        var beforeSecond = await File.ReadAllBytesAsync(Second);
        var firstAttributes = File.GetAttributes(First);
        var secondAttributes = File.GetAttributes(Second);
        var outputs = await PrepareAsync();
        var callbackCalled = false;
        var result = await VisualBasicSettingsOutputBatch.PublishAsync(outputs, _ =>
        {
            callbackCalled = true;
            return Task.FromResult(true);
        });
        Assert.Equal(SettingsOutputBatchStatus.Refused, result.Status);
        Assert.False(callbackCalled);
        Assert.Equal(beforeFirst, await File.ReadAllBytesAsync(First));
        Assert.Equal(beforeSecond, await File.ReadAllBytesAsync(Second));
        Assert.Equal(firstAttributes, File.GetAttributes(First));
        Assert.Equal(secondAttributes, File.GetAttributes(Second));
        AssertNoStages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondMoveFailureRestoresAllActuallyAttemptedWrites(bool failsAfterMove)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var rollbackCalls = 0;
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            (action, _) => { action(); return Task.FromResult(true); },
            action => { rollbackCalls++; action(); return Task.FromResult(true); },
            (index, action) =>
            {
                if (index == 1 && !failsAfterMove) throw new IOException("synthetic failure");
                action();
                if (index == 1) throw new IOException("synthetic failure after move");
            });
        Assert.Equal(SettingsOutputBatchStatus.RolledBack, result.Status);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        Assert.Equal(failsAfterMove ? 2 : 1, rollbackCalls);
        AssertNoStages();
    }

    [Fact]
    public async Task AForeignRewriteIsNotOverwrittenDuringRollback()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            null, null, (index, action) =>
            {
                if (index == 1)
                {
                    File.WriteAllText(First, "foreign");
                    throw new IOException("synthetic failure");
                }
                action();
            });
        Assert.Equal(SettingsOutputBatchStatus.PartialFailure, result.Status);
        Assert.Equal(First, Assert.Single(result.UncertainPaths));
        Assert.Equal("foreign", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task RollbackCanBeDeclinedByTheFinalUiStateCheck()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            (action, _) => { action(); return Task.FromResult(true); },
            _ => Task.FromResult(false),
            (index, action) => { if (index == 1) throw new IOException("synthetic failure"); action(); });
        Assert.Equal(SettingsOutputBatchStatus.PartialFailure, result.Status);
        Assert.Equal(First, Assert.Single(result.UncertainPaths));
        Assert.Equal("first-new", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task ACallbackThrowingAfterRestoreIsCheckedAgainstTheActualFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            (action, _) => { action(); return Task.FromResult(true); },
            action => { action(); throw new IOException("synthetic post-restore failure"); },
            (index, action) => { if (index == 1) throw new IOException("synthetic failure"); action(); });
        Assert.Equal(SettingsOutputBatchStatus.RolledBack, result.Status);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [AvaloniaFact]
    public async Task ANewUiEditDuringFailedCommitDeclinesRollbackOnTheDispatcher()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var editor = new TextBox { Text = "original" };
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
                async (action, _) => await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    action();
                    return true;
                }),
                async action => await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (editor.Text != "original") return false;
                    action();
                    return true;
                }),
                (index, action) =>
                {
                    if (index == 1)
                    {
                        editor.Text = "new in-app edit";
                        throw new IOException("synthetic failure");
                    }
                    action();
                });
            Assert.Equal(SettingsOutputBatchStatus.PartialFailure, result.Status);
            Assert.Equal(First, Assert.Single(result.UncertainPaths));
            Assert.Equal("first-new", await File.ReadAllTextAsync(First));
            Assert.Equal("new in-app edit", editor.Text);
            AssertNoStages();
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task RollbackCallbackThatDoesNotRestoreCannotClaimSuccess()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            (action, _) => { action(); return Task.FromResult(true); },
            _ => Task.FromResult(true),
            (index, action) => { if (index == 1) throw new IOException("synthetic failure"); action(); });
        Assert.Equal(SettingsOutputBatchStatus.PartialFailure, result.Status);
        Assert.Equal(First, Assert.Single(result.UncertainPaths));
        Assert.Equal("first-new", await File.ReadAllTextAsync(First));
        AssertNoStages();
    }

    [Fact]
    public async Task ChangedModePreventsRollbackOfAnotherProcessChange()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var foreignMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            null, null, (index, action) =>
            {
                if (index == 1)
                {
                    File.SetUnixFileMode(First, foreignMode);
                    throw new IOException("synthetic failure");
                }
                action();
            });
        Assert.Equal(SettingsOutputBatchStatus.PartialFailure, result.Status);
        Assert.Equal(First, Assert.Single(result.UncertainPaths));
        Assert.Equal("first-new", await File.ReadAllTextAsync(First));
        Assert.Equal(foreignMode, File.GetUnixFileMode(First));
        AssertNoStages();
    }

    [Fact]
    public async Task CancellationBeforeCommitLeavesBothFilesUnchanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VisualBasicSettingsOutputBatch.PublishAsync(
            outputs, _ => { cancellation.Cancel(); return Task.FromCanceled<bool>(cancellation.Token); }, cancellation.Token));
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task CancellationAfterTheFirstMoveDoesNotInterruptTheBatch()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, cancellation.Token,
            null, null, (index, action) => { action(); if (index == 0) cancellation.Cancel(); });
        Assert.Equal(SettingsOutputBatchStatus.Published, result.Status);
        Assert.Equal("first-new", await File.ReadAllTextAsync(First));
        Assert.Equal("second-new", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task CancellationReportedAfterCommitRunsRollbackWithoutCancellation()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        var result = await VisualBasicSettingsOutputBatch.PublishAsync(outputs, Current, cancellation.Token,
            (action, _) =>
            {
                action();
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            },
            action => { action(); return Task.FromResult(true); });
        Assert.Equal(SettingsOutputBatchStatus.RolledBack, result.Status);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task UnchangedEntryStillHasItsOriginalBytesValidated()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var changed = await VisualBasicSettingsOutput.PrepareTransformedAsync(First, text => text.Replace("old", "new"));
        var unchanged = await VisualBasicSettingsOutput.PrepareTransformedAsync(Second, text => text);
        var checks = 0;
        var result = await VisualBasicSettingsOutputBatch.PublishAsync([changed, unchanged], async _ =>
        {
            checks++;
            if (checks == 2) await File.WriteAllTextAsync(Second, "external");
            return true;
        });
        Assert.Equal(SettingsOutputBatchStatus.Refused, result.Status);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("external", await File.ReadAllTextAsync(Second));
        AssertNoStages();
    }

    [Fact]
    public async Task AnExistingStagingDirectoryIsNeverUsedOrDeleted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var foreignDirectory = Path.Combine(Path.GetDirectoryName(First)!, ".basalt-settings-foreign");
        Directory.CreateDirectory(foreignDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(foreignDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var foreignFile = Path.Combine(foreignDirectory, "keep.txt");
        await File.WriteAllTextAsync(foreignFile, "foreign");
        var stageCalls = 0;
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            null, null, null, _ => { stageCalls++; return foreignDirectory; });
        Assert.Equal(SettingsOutputBatchStatus.Refused, result.Status);
        Assert.Equal(1, stageCalls);
        Assert.Equal("foreign", await File.ReadAllTextAsync(foreignFile));
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
    }

    [Fact]
    public async Task AStagingDirectorySymlinkIsNeverUsedOrDeleted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var foreignDirectory = Path.Combine(_root, "foreign");
        Directory.CreateDirectory(foreignDirectory);
        var foreignFile = Path.Combine(foreignDirectory, "keep.txt");
        await File.WriteAllTextAsync(foreignFile, "foreign");
        var link = Path.Combine(Path.GetDirectoryName(First)!, ".basalt-settings-link");
        Directory.CreateSymbolicLink(link, foreignDirectory);
        var result = await VisualBasicSettingsOutputBatch.PublishForTestsAsync(outputs, Current, default,
            null, null, null, _ => link);
        Assert.Equal(SettingsOutputBatchStatus.Refused, result.Status);
        Assert.Equal("foreign", await File.ReadAllTextAsync(foreignFile));
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        Assert.Equal("second-old", await File.ReadAllTextAsync(Second));
    }

    [Fact]
    public async Task DifferentAliasesOfTheSameFileAreRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var alias = Path.Combine(_root, "designer-alias.vb");
        File.CreateSymbolicLink(alias, First);
        var first = await VisualBasicSettingsOutput.PrepareTransformedAsync(First, text => text.Replace("old", "new"));
        var second = await VisualBasicSettingsOutput.PrepareTransformedAsync(alias, text => text.Replace("old", "new"));
        var result = await VisualBasicSettingsOutputBatch.PublishAsync([first, second], Current);
        Assert.Equal(SettingsOutputBatchStatus.Refused, result.Status);
        Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        AssertNoStages();
    }

    [Fact]
    public async Task DuplicatePhysicalTargetsAndReadonlyTargetsAreRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Changed settings publication is currently unavailable on Windows.");
        await CreateFilesAsync();
        var outputs = await PrepareAsync();
        var duplicate = await VisualBasicSettingsOutputBatch.PublishAsync([outputs[0], outputs[0]], Current);
        Assert.Equal(SettingsOutputBatchStatus.Refused, duplicate.Status);
        if (OperatingSystem.IsWindows())
            File.SetAttributes(Second, File.GetAttributes(Second) | FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(Second, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            outputs = await PrepareAsync();
            var readOnly = await PublishAsync(outputs);
            Assert.Equal(SettingsOutputBatchStatus.Refused, readOnly.Status);
            Assert.Equal("first-old", await File.ReadAllTextAsync(First));
        }
        finally
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(Second, FileAttributes.Normal);
            else File.SetUnixFileMode(Second, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        AssertNoStages();
    }

    private async Task CreateFilesAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(First)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Second)!);
        await File.WriteAllTextAsync(First, "first-old");
        await File.WriteAllTextAsync(Second, "second-old", new UnicodeEncoding(false, true));
    }

    private async Task<VisualBasicSettingsOutput[]> PrepareAsync() =>
    [
        await VisualBasicSettingsOutput.PrepareTransformedAsync(First, text => text.Replace("old", "new")),
        await VisualBasicSettingsOutput.PrepareTransformedAsync(Second, text => text.Replace("old", "new"))
    ];

    private static Task<SettingsOutputBatchResult> PublishAsync(VisualBasicSettingsOutput[] outputs) =>
        VisualBasicSettingsOutputBatch.PublishAsync(outputs, Current);

    private static Task<bool> Current(CancellationToken cancellationToken) => Task.FromResult(true);

    private void AssertNoStages() => Assert.Empty(Directory.GetDirectories(_root, ".basalt-settings-*", SearchOption.AllDirectories));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
