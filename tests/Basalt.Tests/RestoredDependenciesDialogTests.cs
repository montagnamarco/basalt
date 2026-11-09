using System.Collections.Immutable;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed partial class RestoredDependenciesDialogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-restored-dependencies-").FullName;

    [AvaloniaFact]
    public async Task TheReferencesActionShowsTheLastRestoreWithoutEditingEitherFile()
    {
        const string projectXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Example.Direct" Version="1.0.0" /></ItemGroup>
            </Project>
            """;
        var projectPath = Path.Combine(_root, "App.vbproj");
        var assetsDirectory = Directory.CreateDirectory(Path.Combine(_root, "obj")).FullName;
        var assetsPath = Path.Combine(assetsDirectory, "project.assets.json");
        await File.WriteAllTextAsync(projectPath, projectXml);
        var assetsJson = SnapshotJson(projectPath);
        await File.WriteAllTextAsync(assetsPath, assetsJson);
        var discoveryCalls = 0;
        var dialog = new ReferencesDialog(projectPath, [], projectXml,
            packageCatalogFactory: () => throw new InvalidOperationException("No catalog request is expected."),
            sourceDiscovery: (_, _) =>
            {
                discoveryCalls++;
                throw new InvalidOperationException("No source discovery is expected.");
            });
        dialog.Show();
        try
        {
            var tabs = Assert.Single(dialog.GetVisualDescendants().OfType<TabControl>());
            tabs.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();
            var openSnapshot = Assert.Single(dialog.GetVisualDescendants().OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) == "RestoredDependencies"));
            openSnapshot.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var snapshotWindow = Assert.Single(dialog.OwnedWindows);
            try
            {
                await WaitForTextAsync(snapshotWindow, "Example.Transitive");
                Assert.Contains(snapshotWindow.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "2.0.0");
                Assert.Equal(projectXml, dialog.WorkingXmlForTests);
                Assert.Null(dialog.AcceptedXml);
                Assert.Equal(projectXml, await File.ReadAllTextAsync(projectPath));
                Assert.Equal(assetsJson, await File.ReadAllTextAsync(assetsPath));
                Assert.Equal(0, discoveryCalls);
            }
            finally
            {
                snapshotWindow.Close();
            }
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task SnapshotSourceActionsAreAvailableOnTheRealDialog()
    {
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(projectPath, (_, _) => Task.FromResult(
            Result(projectPath, Target("net10.0", "Example.Package"))));
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Contains(buttons, button => AutomationProperties.GetAutomationId(button) == "ChooseSnapshot");
            Assert.Contains(buttons, button => AutomationProperties.GetAutomationId(button) == "DefaultSnapshot");
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshIgnoresAnOlderResultOrError(bool oldRequestFails)
    {
        var first = new TaskCompletionSource<RestoredPackageSnapshotResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<RestoredPackageSnapshotResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken firstCancellation = default;
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(projectPath, (_, cancellationToken) =>
        {
            calls++;
            if (calls == 1)
            {
                firstCancellation = cancellationToken;
                return first.Task;
            }
            return second.Task;
        });
        dialog.Show();
        try
        {
            var oldLoad = dialog.CurrentLoadForTests;
            dialog.RefreshButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var currentLoad = dialog.CurrentLoadForTests;
            Assert.True(firstCancellation.IsCancellationRequested);
            second.SetResult(Result(projectPath, Target("net10.0", "Current.Package")));
            await currentLoad;
            var currentStatus = dialog.StatusForTests;

            if (oldRequestFails) first.SetException(new IOException("An obsolete read failed."));
            else first.SetResult(Result(projectPath, Target("net10.0", "Obsolete.Package")));
            await oldLoad;

            Assert.Equal(currentStatus, dialog.StatusForTests);
            Assert.Equal("Current.Package", Assert.Single(Packages(dialog)).Id);
            Assert.Equal(2, calls);
        }
        finally
        {
            first.TrySetResult(Result(projectPath, Target("net10.0", "Obsolete.Package")));
            second.TrySetResult(Result(projectPath, Target("net10.0", "Current.Package")));
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClosingCancelsTheReadAndRefusesAQueuedRefresh()
    {
        var pending = new TaskCompletionSource<RestoredPackageSnapshotResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken cancellation = default;
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(projectPath, (_, token) =>
        {
            calls++;
            cancellation = token;
            return pending.Task;
        });
        dialog.Show();
        var load = dialog.CurrentLoadForTests;
        var status = dialog.StatusForTests;
        dialog.Close();
        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(dialog.RefreshButtonForTests.IsEnabled);
        dialog.RefreshButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        pending.SetResult(Result(projectPath, Target("net10.0", "Late.Package")));
        await load;

        Assert.Equal(1, calls);
        Assert.Equal(status, dialog.StatusForTests);
        Assert.Empty(Packages(dialog));
    }

    [AvaloniaTheory]
    [InlineData(RestoredPackageSnapshotUnavailableReason.Missing)]
    [InlineData(RestoredPackageSnapshotUnavailableReason.Unsupported)]
    [InlineData(RestoredPackageSnapshotUnavailableReason.NotOwned)]
    [InlineData(RestoredPackageSnapshotUnavailableReason.Unreadable)]
    public async Task AnUnavailableSnapshotDoesNotLeaveOldPackagesVisible(RestoredPackageSnapshotUnavailableReason reason)
    {
        var calls = 0;
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(projectPath, (_, _) => Task.FromResult(
            ++calls == 1
                ? Result(projectPath, Target("net10.0", "Earlier.Package"))
                : new RestoredPackageSnapshotResult(null, reason)));
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            Assert.Single(Packages(dialog));
            dialog.RefreshButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.CurrentLoadForTests;

            Assert.Empty(Packages(dialog));
            Assert.Equal(-1, dialog.TargetSelectorForTests.SelectedIndex);
            Assert.NotEqual(Localizer.Get(StringKeys.RestoredDependenciesLoading), dialog.StatusForTests);
            Assert.NotEqual(Localizer.Get(StringKeys.RestoredDependenciesPackageCount, 0), dialog.StatusForTests);
            Assert.False(string.IsNullOrWhiteSpace(dialog.StatusForTests));
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task RefreshPreservesTheSelectedTargetByNameAndTheMinimumWindowRendersPackages()
    {
        const string runtimeTarget = "net10.0/win-x64";
        var calls = 0;
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new RestoredDependenciesDialog(projectPath, (_, _) => Task.FromResult(
            ++calls == 1
                ? Result(projectPath, Target("net10.0", "Base.Package"), Target(runtimeTarget, "Runtime.Package"))
                : Result(projectPath, Target(runtimeTarget, "Updated.Package"), Target("net10.0", "Base.Package"))));
        dialog.Width = 520;
        dialog.Height = 400;
        dialog.Show();
        try
        {
            await dialog.CurrentLoadForTests;
            dialog.TargetSelectorForTests.SelectedItem = runtimeTarget;
            Assert.Equal("Runtime.Package", Assert.Single(Packages(dialog)).Id);
            dialog.RefreshButtonForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.CurrentLoadForTests;
            Assert.Equal(runtimeTarget, dialog.TargetSelectorForTests.SelectedItem);
            Assert.Equal("Updated.Package", Assert.Single(Packages(dialog)).Id);
            dialog.PackageListForTests.SelectedIndex = -1;
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var raster = Raster.Of(dialog);
            var packageBounds = Raster.BoundsIn(dialog.PackageListForTests, dialog);
            var targetBounds = Raster.BoundsIn(dialog.TargetSelectorForTests, dialog);
            var packageText = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.Text == "Updated.Package"));
            var textBounds = Raster.BoundsIn(packageText, dialog);
            Assert.True(packageBounds.Width > 0 && packageBounds.Height > 0);
            Assert.True(packageBounds.X >= 0 && packageBounds.Y >= 0);
            Assert.True(packageBounds.Right <= 520 && packageBounds.Bottom <= 400);
            Assert.True(targetBounds.Right <= 520 && targetBounds.Bottom <= 400);
            Assert.True(textBounds.Width > 0 && textBounds.Height > 0);
            Assert.True(textBounds.X >= packageBounds.X && textBounds.Y >= packageBounds.Y);
            Assert.True(textBounds.Right <= packageBounds.Right && textBounds.Bottom <= packageBounds.Bottom);
            Assert.True(raster.BestContrastAgainst(textBounds, Colors.White) > 1.05);
            Assert.True(raster.BestContrastAgainst(targetBounds, Colors.White) > 1.05);
            var chooseBounds = Raster.BoundsIn(dialog.ChooseSnapshotButtonForTests, dialog);
            var defaultBounds = Raster.BoundsIn(dialog.DefaultSnapshotButtonForTests, dialog);
            Assert.True(chooseBounds.X >= 0 && chooseBounds.Y >= 0 && chooseBounds.Right <= 520 && chooseBounds.Bottom <= 400);
            Assert.True(defaultBounds.X >= 0 && defaultBounds.Y >= 0 && defaultBounds.Right <= 520 && defaultBounds.Bottom <= 400);
            Assert.Equal(Localizer.Get(StringKeys.RestoredDependenciesChooseSnapshot), AutomationProperties.GetName(dialog.ChooseSnapshotButtonForTests));
            var chooseText = Assert.Single(dialog.ChooseSnapshotButtonForTests.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == Localizer.Get(StringKeys.RestoredDependenciesChooseSnapshot));
            var chooseTextBounds = Raster.BoundsIn(chooseText, dialog);
            Assert.True(chooseTextBounds.Width > 0 && chooseTextBounds.Height > 0);
            Assert.True(chooseTextBounds.X >= chooseBounds.X && chooseTextBounds.Right <= chooseBounds.Right);
            Assert.True(raster.BestContrastAgainst(chooseTextBounds, Colors.White) > 1.05);
            using var bitmap = new RenderTargetBitmap(new PixelSize(520, 400));
            bitmap.Render(dialog);
            bitmap.Save(Path.Combine(Path.GetTempPath(), "basalt-restored-dependencies.png"));
        }
        finally
        {
            dialog.Close();
        }
    }

    private static IEnumerable<RestoredPackage> Packages(RestoredDependenciesDialog dialog) =>
        dialog.PackageListForTests.ItemsSource as IEnumerable<RestoredPackage> ?? [];

    private static RestoredPackageTarget Target(string name, string packageId) =>
        new(name, [new RestoredPackage(packageId, "1.0.0", RestoredPackageKind.Direct, [])]);

    private static RestoredPackageSnapshotResult Result(string projectPath, params RestoredPackageTarget[] targets) =>
        new(new RestoredPackageSnapshot(projectPath, Path.Combine(Path.GetDirectoryName(projectPath)!, "obj", "project.assets.json"),
            targets.ToImmutableArray()), RestoredPackageSnapshotUnavailableReason.None);

    private static async Task WaitForTextAsync(Window window, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == expected))
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static string SnapshotJson(string projectPath) => $$"""
        {
          "version": 4,
          "targets": { "net10.0": {
            "Example.Direct/1.0.0": { "type": "package", "dependencies": { "Example.Transitive": "2.0.0" } },
            "Example.Transitive/2.0.0": { "type": "package" }
          } },
          "libraries": {
            "Example.Direct/1.0.0": { "type": "package" },
            "Example.Transitive/2.0.0": { "type": "package" }
          },
          "project": {
            "restore": { "projectPath": {{JsonSerializer.Serialize(projectPath)}} },
            "frameworks": { "net10.0": {
              "targetAlias": "net10.0", "framework": "net10.0",
              "dependencies": { "Example.Direct": { "target": "Package", "version": "[1.0.0, )" } }
            } }
          }
        }
        """;

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
