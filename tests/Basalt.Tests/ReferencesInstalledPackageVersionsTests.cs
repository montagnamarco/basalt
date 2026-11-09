using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class ReferencesInstalledPackageVersionsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-installed-versions-").FullName;
    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.1" /></ItemGroup>
        </Project>
        """;

    [AvaloniaFact]
    public async Task KeyboardLoadsInstalledPackageVersionsWithoutSelectingOrEditingOne()
    {
        var catalog = new Catalog { Versions = Task.FromResult<IReadOnlyList<string>>(["14.0.0", "13.0.1"]) };
        var (dialog, projectPath, discoveryCalls) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            Assert.Equal(0, catalog.VersionCalls);
            Assert.Equal(0, discoveryCalls());
            var button = FindLoadVersionsButton(dialog);
            Assert.Equal(button.Content, AutomationProperties.GetName(button));
            Assert.True(button.IsEnabled);
            Assert.True(button.Focus());
            dialog.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            dialog.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            await WaitForAsync(() => catalog.VersionCalls == 1 && dialog.PackageVersionsForTests.Count == 2);

            Assert.Equal("Newtonsoft.Json", catalog.LastId);
            Assert.Equal(1, catalog.VersionCalls);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.Equal(-1, dialog.PackageVersionSelectorForTests.SelectedIndex);
            Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
            Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
            Assert.Null(dialog.AcceptedXml);

            dialog.PackageVersionSelectorForTests.SelectedIndex = 0;
            Assert.Equal("14.0.0", dialog.PackageVersionForTests);
            Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
            var add = dialog.GetVisualDescendants().OfType<Button>()
                .Single(candidate => Equals(candidate.Content, Localizer.Get(StringKeys.ReferencesAdd)));
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("14.0.0", Assert.Single(ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests)).Version);
            Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
            dialog.CancelButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Null(dialog.AcceptedXml);
            Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditingAndRestoringEitherFieldRejectsAStaleReply(bool editId)
    {
        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Catalog { Versions = delayed.Task };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, catalog.VersionCalls);
            dialog.SetPackageFieldsForTests(editId ? "Other.Package" : "Newtonsoft.Json", editId ? "13.0.1" : "9.0.0");
            dialog.SetPackageFieldsForTests("Newtonsoft.Json", "13.0.1");
            delayed.SetResult(["14.0.0"]);
            await WaitForAsync(() => catalog.Completed);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(dialog.PackageVersionsForTests);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.True(catalog.CancellationWasRequested);
            Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task WhitespaceAroundTheIdIsTrimmedForLookupWithoutChangingTheField()
    {
        var catalog = new Catalog { Versions = Task.FromResult<IReadOnlyList<string>>(["14.0.0"]) };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SetPackageFieldsForTests("  Newtonsoft.Json  ", "13.0.1");
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => catalog.VersionCalls == 1 && dialog.PackageVersionsForTests.Count == 1);
            Assert.Equal("Newtonsoft.Json", catalog.LastId);
            Assert.Equal("  Newtonsoft.Json  ", dialog.PackageIdForTests);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.Equal(-1, dialog.PackageVersionSelectorForTests.SelectedIndex);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingSourcesRetiresTheOldCatalogOnlyAfterItsVersionRequestFinishes(bool failOld)
    {
        var firstUri = new Uri("https://first.invalid/index.json");
        var secondUri = new Uri("https://second.invalid/index.json");
        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Catalog { Versions = delayed.Task };
        var second = new Catalog { Versions = Task.FromResult<IReadOnlyList<string>>(["3.0.0"]) };
        var discoveries = 0;
        var dialog = new ReferencesDialog(Path.Combine(_root, "App.vbproj"), [], ProjectXml,
            sourceDiscovery: (_, _) => { discoveries++; return Task.FromResult<IReadOnlyList<Uri>>([firstUri, secondUri]); },
            sourceCatalogFactory: source => source == firstUri ? first : second);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();
            await WaitForAsync(() => dialog.PackageSourcesForTests.SelectedIndex == 0);
            Assert.Equal(1, discoveries);
            dialog.SelectInstalledPackageForTests(0);
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, first.VersionCalls);
            dialog.PackageSourcesForTests.SelectedIndex = 1;
            Assert.False(first.Disposed);
            dialog.SetPackageFieldsForTests("Other.Package", "2.0.0");
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => second.VersionCalls == 1 && dialog.PackageVersionsForTests.Count == 1);
            if (failOld) delayed.SetException(new InvalidOperationException("secret"));
            else delayed.SetResult(["99.0.0"]);
            await WaitForAsync(() => first.Completed && first.Disposed);
            Assert.True(first.CancellationWasRequested);
            Assert.Equal("Other.Package", dialog.PackageIdForTests);
            Assert.Equal("2.0.0", dialog.PackageVersionForTests);
            Assert.Equal(["3.0.0"], dialog.PackageVersionsForTests);
            Assert.Equal("", dialog.PackageSearchMessageForTests);
            Assert.Equal(-1, dialog.PackageVersionSelectorForTests.SelectedIndex);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task InstalledSelectionAfterSearchKeepsItsVersionWhenPrereleaseChanges()
    {
        var catalog = new Catalog
        {
            SearchResults = [new NuGetPackageSearchResult("Other.Package", "2.0.0", null, null)],
            Versions = Task.FromResult<IReadOnlyList<string>>(["2.0.0"])
        };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.SetPackageSearchQueryForTests("other");
        await dialog.SearchPackagesForTestsAsync();
        await dialog.SelectPackageSearchResultForTestsAsync(0);
        Assert.Equal(1, catalog.VersionCalls);
        dialog.SelectInstalledPackageForTests(0);
        Assert.Equal("13.0.1", dialog.PackageVersionForTests);
        Assert.Equal(1, catalog.VersionCalls);
        dialog.SetIncludePrereleaseForTests(true);
        Assert.Equal("13.0.1", dialog.PackageVersionForTests);
    }

    [AvaloniaFact]
    public async Task EmptyAndFailedLookupsPreserveTheEnteredVersionAndHideDetails()
    {
        var catalog = new Catalog();
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => catalog.VersionCalls == 1 && catalog.Completed);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.Empty(dialog.PackageVersionsForTests);
            dialog.SetIncludePrereleaseForTests(true);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);

            catalog.Versions = Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("secret"));
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => catalog.VersionCalls == 2);
            Assert.True(catalog.LastIncludedPrerelease);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.Equal(Localizer.Get(StringKeys.ReferencesPackageSourceRequestFailed), dialog.PackageSearchMessageForTests);
            Assert.DoesNotContain("secret", dialog.PackageSearchMessageForTests);
            Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task SearchingCancelsAnOldLookupWithoutBlockingANewExplicitLookup()
    {
        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Catalog { Versions = delayed.Task };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            var button = FindLoadVersionsButton(dialog);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, catalog.VersionCalls);
            Assert.False(button.IsEnabled);
            await dialog.SearchPackagesForTestsAsync();
            Assert.True(button.IsEnabled);
            catalog.Versions = Task.FromResult<IReadOnlyList<string>>(["14.0.0"]);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => catalog.VersionCalls == 2 && dialog.PackageVersionsForTests.Count == 1);
            delayed.SetResult(["99.0.0"]);
            await WaitForAsync(() => catalog.CompletionCount == 2);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["14.0.0"], dialog.PackageVersionsForTests);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task AnOldErrorAfterFieldChangesCannotReplaceCurrentMessage()
    {
        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Catalog { Versions = delayed.Task };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            dialog.SetPackageFieldsForTests("Other", "13.0.1");
            dialog.SetPackageFieldsForTests("Newtonsoft.Json", "13.0.1");
            delayed.SetException(new InvalidOperationException("secret"));
            await WaitForAsync(() => catalog.Completed);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", dialog.PackageSearchMessageForTests);
            Assert.Equal("13.0.1", dialog.PackageVersionForTests);
            Assert.True(catalog.CancellationWasRequested);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingDuringLookupWaitsForTheCatalogLeaseAndRejectsLateVersions()
    {
        var delayed = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Catalog { Versions = delayed.Task };
        var (dialog, _, _) = CreateDialog(catalog);
        dialog.Show();
        dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        dialog.SelectInstalledPackageForTests(0);
        FindLoadVersionsButton(dialog).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, catalog.VersionCalls);
        dialog.Close();
        Assert.False(catalog.Disposed);
        delayed.SetResult(["14.0.0"]);
        await WaitForAsync(() => catalog.Completed && catalog.Disposed);
        Assert.Empty(dialog.PackageVersionsForTests);
        Assert.Equal("13.0.1", dialog.PackageVersionForTests);
    }

    [AvaloniaFact]
    public void AQueuedClickAfterCloseCannotCreateAnotherCatalog()
    {
        var catalogCalls = 0;
        var catalog = new Catalog();
        var dialog = new ReferencesDialog(Path.Combine(_root, "App.vbproj"), [], ProjectXml,
            packageCatalogFactory: () => { catalogCalls++; return catalog; },
            sourceDiscovery: (_, _) => throw new InvalidOperationException());
        dialog.Show();
        dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        dialog.SelectInstalledPackageForTests(0);
        var button = FindLoadVersionsButton(dialog);
        Assert.True(button.IsEnabled);
        dialog.Close();
        Assert.False(button.IsEnabled);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, catalogCalls);
        Assert.Equal(0, catalog.VersionCalls);
    }

    [AvaloniaFact]
    public void CentralManagementDisablesTheExplicitLookup()
    {
        var catalog = new Catalog();
        var project = ProjectXml.Replace("<TargetFramework>", "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally><TargetFramework>", StringComparison.Ordinal);
        var dialog = new ReferencesDialog(Path.Combine(_root, "App.vbproj"), [], project,
            packageCatalogFactory: () => catalog,
            sourceDiscovery: (_, _) => throw new InvalidOperationException());
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            dialog.SelectInstalledPackageForTests(0);
            var button = FindLoadVersionsButton(dialog);
            Assert.False(button.IsEnabled);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, catalog.VersionCalls);
            Assert.Equal(project, dialog.WorkingXmlForTests);
        }
        finally { dialog.Close(); }
    }

    private (ReferencesDialog Dialog, string ProjectPath, Func<int> DiscoveryCalls) CreateDialog(Catalog catalog)
    {
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, ProjectXml);
        var discoveryCalls = 0;
        var dialog = new ReferencesDialog(projectPath, [], ProjectXml,
            packageCatalogFactory: () => catalog,
            sourceDiscovery: (_, _) => { discoveryCalls++; throw new InvalidOperationException(); });
        return (dialog, projectPath, () => discoveryCalls);
    }

    private static Button FindLoadVersionsButton(ReferencesDialog dialog)
    {
        var button = dialog.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(candidate => Equals(candidate.Content, Localizer.Get(StringKeys.ReferencesPackageLoadVersions)));
        return Assert.IsType<Button>(button);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Catalog : INuGetPackageCatalog
    {
        public Task<IReadOnlyList<string>> Versions { get; set; } = Task.FromResult<IReadOnlyList<string>>([]);
        public IReadOnlyList<NuGetPackageSearchResult> SearchResults { get; init; } = [];
        public int VersionCalls { get; private set; }
        public string? LastId { get; private set; }
        public bool CancellationWasRequested { get; private set; }
        public bool Completed { get; private set; }
        public int CompletionCount { get; private set; }
        public bool Disposed { get; private set; }
        public bool LastIncludedPrerelease { get; private set; }
        public Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(string query, bool includePrerelease, CancellationToken cancellationToken = default) =>
            Task.FromResult(SearchResults);
        public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, bool includePrerelease, CancellationToken cancellationToken = default)
        {
            VersionCalls++;
            LastId = packageId;
            LastIncludedPrerelease = includePrerelease;
            try { return await Versions; }
            finally
            {
                CancellationWasRequested = cancellationToken.IsCancellationRequested;
                Completed = true;
                CompletionCount++;
            }
        }
        public void Dispose() => Disposed = true;
    }
}
