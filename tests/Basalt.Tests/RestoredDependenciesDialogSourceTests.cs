using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed partial class RestoredDependenciesDialogTests
{
    [AvaloniaFact]
    public async Task ChoosingOwnedSnapshotCancelWrongProjectAndDefaultNeverModifyFiles()
    {
        var project = Path.Combine(_root, "App.vbproj");
        var defaultPath = Path.Combine(_root, "obj", "project.assets.json");
        var customPath = Path.Combine(_root, "custom", "project.assets.json");
        var wrongPath = Path.Combine(_root, "wrong", "project.assets.json");
        Directory.CreateDirectory(Path.GetDirectoryName(defaultPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(customPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(wrongPath)!);
        const string projectXml = "<Project />";
        var defaultJson = SnapshotJson(project);
        var customJson = defaultJson.Replace("Example.Direct", "Custom.Direct");
        var wrongJson = SnapshotJson(Path.Combine(_root, "Other.vbproj"));
        await File.WriteAllTextAsync(project, projectXml);
        await File.WriteAllTextAsync(defaultPath, defaultJson);
        await File.WriteAllTextAsync(customPath, customJson);
        await File.WriteAllTextAsync(wrongPath, wrongJson);
        var choices = new Queue<string?>([customPath, null, wrongPath]);
        var dialog = new RestoredDependenciesDialog(project, chooseSnapshot: () => Task.FromResult(choices.Dequeue()));
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            Assert.Contains(Packages(dialog), package => package.Id == "Example.Direct");
            await ChooseAsync(dialog);
            Assert.Equal(customPath, dialog.AssetsPathForTests);
            Assert.Contains(Packages(dialog), package => package.Id == "Custom.Direct");
            Assert.Equal("net10.0", dialog.TargetSelectorForTests.SelectedItem);
            Assert.Contains(customPath, dialog.SourceForTests.Text);
            Assert.Contains(customPath, Assert.IsType<string>(ToolTip.GetTip(dialog.SourceForTests)));
            await ChooseAsync(dialog);
            Assert.Equal(customPath, dialog.AssetsPathForTests);
            Assert.Contains(Packages(dialog), package => package.Id == "Custom.Direct");
            await ChooseAsync(dialog);
            Assert.Empty(Packages(dialog));
            Assert.Equal(Localizer.Get(StringKeys.RestoredDependenciesNotOwned), dialog.StatusForTests);
            dialog.DefaultSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.CurrentLoadForTests;
            Assert.Null(dialog.AssetsPathForTests);
            Assert.Contains(Packages(dialog), package => package.Id == "Example.Direct");
            Assert.Equal(projectXml, await File.ReadAllTextAsync(project));
            Assert.Equal(defaultJson, await File.ReadAllTextAsync(defaultPath));
            Assert.Equal(customJson, await File.ReadAllTextAsync(customPath));
            Assert.Equal(wrongJson, await File.ReadAllTextAsync(wrongPath));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("relative/project.assets.json")]
    [InlineData("/tmp/other.json")]
    [InlineData("https://example.invalid/project.assets.json")]
    [InlineData("//server/share/project.assets.json")]
    [InlineData("\\\\server\\share\\project.assets.json")]
    public async Task InvalidSelectionNeverStartsARead(string path)
    {
        var calls = 0;
        var project = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(project, chooseSnapshot: () => Task.FromResult<string?>(path),
            readSnapshotWithPath: (_, _, _) =>
            {
                calls++;
                return Task.FromResult(Result(project, Target("net10.0", "Existing.Package")));
            });
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            await ChooseAsync(dialog);
            Assert.Equal(1, calls);
            Assert.Null(dialog.AssetsPathForTests);
            Assert.Single(Packages(dialog));
            Assert.Equal(Localizer.Get(StringKeys.RestoredDependenciesInvalidSource), dialog.StatusForTests);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LatePickerCannotChangeDefaultOrReadAfterClose(bool close, bool fail)
    {
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var project = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(project, chooseSnapshot: () => pending.Task,
            readSnapshotWithPath: (_, _, _) =>
            {
                calls++;
                return Task.FromResult(Result(project, Target("net10.0", "Existing.Package")));
            });
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var picker = dialog.CurrentPickerForTests;
            if (close) dialog.Close();
            else
            {
                dialog.DefaultSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await dialog.CurrentLoadForTests;
            }
            var expectedCalls = calls;
            var expectedStatus = dialog.StatusForTests;
            if (fail) pending.SetException(new IOException("Obsolete picker failure"));
            else pending.SetResult(Path.Combine(_root, "custom", "project.assets.json"));
            await picker;
            Assert.Equal(expectedCalls, calls);
            Assert.Equal(expectedStatus, dialog.StatusForTests);
            Assert.Equal("Existing.Package", Assert.Single(Packages(dialog)).Id);
            Assert.Null(dialog.AssetsPathForTests);
            if (close)
            {
                Assert.False(dialog.ChooseSnapshotButtonForTests.IsEnabled);
                dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(expectedCalls, calls);
            }
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultRejectsAnOlderCustomLoadOrError(bool fail)
    {
        var pending = new TaskCompletionSource<RestoredPackageSnapshotResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var project = Path.Combine(_root, "App.vbproj");
        var custom = Path.Combine(_root, "custom", "project.assets.json");
        CancellationToken oldCancellation = default;
        var dialog = new RestoredDependenciesDialog(project, chooseSnapshot: () => Task.FromResult<string?>(custom),
            readSnapshotWithPath: (_, path, token) =>
            {
                if (path is null) return Task.FromResult(Result(project, Target("net10.0", "Default.Package")));
                oldCancellation = token;
                return pending.Task;
            });
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.CurrentPickerForTests;
            var oldLoad = dialog.CurrentLoadForTests;
            dialog.DefaultSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.CurrentLoadForTests;
            Assert.True(oldCancellation.IsCancellationRequested);
            if (fail) pending.SetException(new IOException("Obsolete synthetic failure"));
            else pending.SetResult(Result(project, Target("net10.0", "Obsolete.Package")));
            await oldLoad;
            Assert.Null(dialog.AssetsPathForTests);
            Assert.Equal("Default.Package", Assert.Single(Packages(dialog)).Id);
        }
        finally
        {
            pending.TrySetResult(Result(project, Target("net10.0", "Obsolete.Package")));
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task NewerPickerWinsEvenWhenOlderPickerCompletesLast()
    {
        var older = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var project = Path.Combine(_root, "App.vbproj");
        var selected = Path.Combine(_root, "selected", "project.assets.json");
        var pickerCalls = 0;
        var loads = 0;
        var dialog = new RestoredDependenciesDialog(project, chooseSnapshot: () => ++pickerCalls == 1 ? older.Task : newer.Task,
            readSnapshotWithPath: (_, _, _) =>
            {
                loads++;
                return Task.FromResult(Result(project, Target("net10.0", "Current.Package")));
            });
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var first = dialog.CurrentPickerForTests;
            dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var second = dialog.CurrentPickerForTests;
            newer.SetResult(selected);
            await second;
            await dialog.CurrentLoadForTests;
            older.SetResult(Path.Combine(_root, "old", "project.assets.json"));
            await first;
            Assert.Equal(selected, dialog.AssetsPathForTests);
            Assert.Equal(2, loads);
        }
        finally
        {
            older.TrySetResult(null);
            newer.TrySetResult(null);
            dialog.Close();
        }
    }

    private static async Task ChooseAsync(RestoredDependenciesDialog dialog)
    {
        dialog.ChooseSnapshotButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await dialog.CurrentPickerForTests;
        await dialog.CurrentLoadForTests;
    }
}
