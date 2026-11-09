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

public sealed class ReferencesPackageBrowserLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-package-browser-layout-").FullName;

    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
          </ItemGroup>
        </Project>
        """;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [AvaloniaFact]
    public async Task MinimumSizePackageBrowserRendersSearchAndTheScrolledAddAction()
    {
        var dialog = CreateDialog(() => new FakeCatalog());
        dialog.Width = 560;
        dialog.Height = 520;
        dialog.Show();

        var tabs = dialog.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();

        dialog.SetPackageSearchQueryForTests("packages");
        await dialog.SearchPackagesForTestsAsync();
        await dialog.SelectPackageSearchResultForTestsAsync(0);
        dialog.UpdateLayout();

        var searchButton = dialog.PackageSearchButtonForTests;
        var searchName = AutomationProperties.GetName(searchButton);
        Assert.Equal(Localizer.Get(StringKeys.ReferencesPackageSearch), searchName);
        Assert.Equal(
            Localizer.Get(StringKeys.ReferencesPackageSearchPrompt),
            AutomationProperties.GetName(dialog.PackageSearchInputForTests));
        Assert.Equal(
            Localizer.Get(StringKeys.ReferencesPackageIncludePrerelease),
            AutomationProperties.GetName(dialog.IncludePrereleaseToggleForTests));
        Assert.Equal(
            Localizer.Get(StringKeys.ReferencesPackageBrowse),
            AutomationProperties.GetName(dialog.PackageSearchResultsListForTests));
        Assert.Equal(
            Localizer.Get(StringKeys.ReferencesPackageVersionSelect),
            AutomationProperties.GetName(dialog.PackageVersionSelectorForTests));
        Assert.Equal(560, dialog.Bounds.Width);
        Assert.Equal(520, dialog.Bounds.Height);

        var searchRaster = Raster.Of(dialog);
        var searchBounds = Raster.BoundsIn(searchButton, dialog);
        var searchScreenshot = SaveScreenshot(dialog, "basalt-nuget-package-browser-search.png");
        Assert.True(searchBounds.Width > 0 && searchBounds.Height > 0,
            $"The Search button is not laid out: {searchBounds}.");
        Assert.True(IsInside(searchBounds, new PixelRect(0, 0, 560, 520)));
        Assert.True(searchRaster.BestContrastAgainst(searchBounds, Colors.White) > 1.05);

        var addButton = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, Localizer.Get(StringKeys.ReferencesAdd)));
        dialog.ScrollPackagePageToEndForTests();

        var addRaster = Raster.Of(dialog);
        var addBounds = Raster.BoundsIn(addButton, dialog);
        var loadVersions = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, Localizer.Get(StringKeys.ReferencesPackageLoadVersions)));
        var loadBounds = Raster.BoundsIn(loadVersions, dialog);
        Assert.Equal(Localizer.Get(StringKeys.ReferencesPackageLoadVersions), AutomationProperties.GetName(loadVersions));
        var scrollBounds = Raster.BoundsIn(dialog.PackageScrollViewerForTests, dialog);
        Assert.True(loadBounds.Width > 0 && loadBounds.Height > 0 && IsInside(loadBounds, scrollBounds));
        Assert.True(addRaster.BestContrastAgainst(loadBounds, Colors.White) > 1.05);
        Assert.True(addBounds.Width > 0 && addBounds.Height > 0,
            $"The Add action is not laid out: {addBounds}.");
        Assert.True(IsInside(addBounds, scrollBounds),
            $"The Add action is outside the package viewport: action={addBounds}, viewport={scrollBounds}.");
        Assert.True(IsInside(addBounds, new PixelRect(0, 0, 560, 520)));
        Assert.True(addRaster.BestContrastAgainst(addBounds, Colors.White) > 1.05);
        var addScreenshot = SaveScreenshot(dialog, "basalt-nuget-package-browser-add.png");
        Assert.True(new FileInfo(searchScreenshot).Length > 1000);
        Assert.True(new FileInfo(addScreenshot).Length > 1000);
    }

    [AvaloniaFact]
    public void SelectingAnInstalledPackageSeedsItsIdVersionAndSearchQueryWithoutNetwork()
    {
        var catalog = new FakeCatalog();
        var dialog = CreateDialog(() => catalog);

        dialog.SelectInstalledPackageForTests(0);

        Assert.Equal("Newtonsoft.Json", dialog.PackageIdForTests);
        Assert.Equal("13.0.1", dialog.PackageVersionForTests);
        Assert.Equal("Newtonsoft.Json", dialog.PackageSearchQueryForTests);
        Assert.Equal(0, catalog.SearchCalls);
        Assert.Equal(0, catalog.VersionCalls);
    }

    [AvaloniaFact]
    public void AnOpenProjectUsesItsUnsavedTextAndRetainsItAcrossCancelAndAccept()
    {
        const string unsavedXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Description>Unsaved editor value</Description>
              </PropertyGroup>
            </Project>
            """;
        var projectPath = Path.Combine(_root, "Open.vbproj");
        File.WriteAllText(projectPath, ProjectXml);
        string? acceptedText = null;

        var cancelledDialog = ReferencesDialog.CreateForProject(projectPath, [], unsavedXml, _ =>
        {
            throw new InvalidOperationException("Cancel must not apply the staged project text.");
        });
        Assert.Contains("Unsaved editor value", cancelledDialog.WorkingXmlForTests);
        cancelledDialog.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
        Assert.Null(cancelledDialog.AcceptedXml);

        var acceptedDialog = ReferencesDialog.CreateForProject(
            projectPath, [], unsavedXml, text => acceptedText = text);
        acceptedDialog.SetPackageFieldsForTests("Humanizer", "3.0.0");
        acceptedDialog.AddPackageFromFields();
        acceptedDialog.OkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.NotNull(acceptedText);
        Assert.Contains("Unsaved editor value", acceptedText);
        Assert.Contains("Humanizer", acceptedText);
        Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
    }

    [AvaloniaFact]
    public void AnExplicitProjectFalseOverridesThePropsFileOptIn()
    {
        const string projectXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """;
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, projectXml);

        var dialog = new ReferencesDialog(projectPath, [], projectXml);

        Assert.False(dialog.CentralPackageManagementForTests);
    }

    [AvaloniaFact]
    public void ANearestPackagesPropsWithoutTrueDoesNotEnableCentralPackageManagement()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);
        var nested = Path.Combine(_root, "Nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "Directory.Packages.props"), "<Project />");
        var projectPath = Path.Combine(nested, "App.vbproj");
        File.WriteAllText(projectPath, ProjectXml);

        var dialog = new ReferencesDialog(projectPath, [], ProjectXml);

        Assert.False(dialog.CentralPackageManagementForTests);
    }

    [AvaloniaFact]
    public void ACommentedOutCentralPackagePropertyDoesNotEnableCentralPackageManagement()
    {
        const string projectXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <!-- <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally> -->
            </Project>
            """;
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, projectXml);

        var dialog = new ReferencesDialog(projectPath, [], projectXml);

        Assert.False(dialog.CentralPackageManagementForTests);
    }

    [AvaloniaFact]
    public void AConditionalProjectPropertyDoesNotOverrideTheNearestPropsSettingByGuessing()
    {
        const string projectXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup Condition="'$(UseCentralVersions)' == 'true'">
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """;
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, projectXml);

        var dialog = new ReferencesDialog(projectPath, [], projectXml);

        Assert.False(dialog.CentralPackageManagementForTests);
        var originalXml = dialog.WorkingXmlForTests;
        dialog.SetPackageFieldsForTests("Humanizer", "3.0.0");
        dialog.AddPackageFromFields();
        Assert.Equal(originalXml, dialog.WorkingXmlForTests);
        Assert.True(dialog.PackageManagedCentrallyMessageVisibleForTests);
    }

    [AvaloniaTheory]
    [InlineData("Version=\"\"", "")]
    [InlineData("Version=\" \"", "")]
    [InlineData("Version=\"$(CentralVersion)\"", "")]
    [InlineData("", "<Version Condition=\"'$(Enabled)' == 'true'\">3.0.0</Version>")]
    [InlineData("", "<Version> </Version>")]
    public void MissingOrConditionalCentralVersionMetadataCannotStageAReference(string attributes, string metadata)
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"),
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
            + "</PropertyGroup><ItemGroup><PackageVersion Include=\"Humanizer\" " + attributes + ">"
            + metadata + "</PackageVersion></ItemGroup></Project>");
        var dialog = CreateDialog(() => new FakeCatalog());
        var originalXml = dialog.WorkingXmlForTests;
        dialog.SetPackageFieldsForTests("Humanizer", "3.0.0");

        dialog.AddPackageFromFields();

        Assert.Equal(originalXml, dialog.WorkingXmlForTests);
        Assert.True(dialog.PackageManagedCentrallyMessageVisibleForTests);
    }

    [AvaloniaTheory]
    [InlineData("<PackageVersion Update=\"Humanizer\" Version=\"3.0.0\" />")]
    [InlineData("<PackageVersion Include=\"Humanizer\" Version=\"3.0.0\" /><PackageVersion Remove=\"Humanizer\" />")]
    public void UpdatingOrRemovingACentralItemDoesNotProveAnEffectiveVersion(string items)
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"),
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
            + "</PropertyGroup><ItemGroup>" + items + "</ItemGroup></Project>");
        var dialog = CreateDialog(() => new FakeCatalog());
        var originalXml = dialog.WorkingXmlForTests;
        dialog.SetPackageFieldsForTests("Humanizer", "3.0.0");

        dialog.AddPackageFromFields();

        Assert.Equal(originalXml, dialog.WorkingXmlForTests);
    }

    [AvaloniaTheory]
    [InlineData("Remove")]
    [InlineData("Update")]
    public void ProjectItemMutationsInvalidateACentralIncludeFromThePropsFile(string mutation)
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"),
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
            + "</PropertyGroup><ItemGroup><PackageVersion Include=\"Humanizer\" Version=\"3.0.0\" />"
            + "</ItemGroup></Project>");
        var projectXml = "<Project><ItemGroup><PackageVersion " + mutation
            + "=\"Humanizer\" /></ItemGroup></Project>";
        var projectPath = Path.Combine(_root, "App.vbproj");
        var dialog = new ReferencesDialog(projectPath, [], projectXml);
        dialog.SetPackageFieldsForTests("Humanizer", "3.0.0");

        dialog.AddPackageFromFields();

        Assert.Equal(projectXml, dialog.WorkingXmlForTests);
    }

    [AvaloniaFact]
    public void ACentralReferenceWithoutAPackageVersionIsNotStaged()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Humanizer" />
              </ItemGroup>
            </Project>
            """);
        var dialog = CreateDialog(() => new FakeCatalog());
        dialog.SetPackageFieldsForTests("Humanizer", "3.0.0");

        dialog.AddPackageFromFields();

        Assert.DoesNotContain(
            ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests),
            package => package.Id == "Humanizer");
        Assert.Equal(
            Localizer.Get(StringKeys.ReferencesPackageMissingCentralVersion),
            dialog.PackageMessageForTests);
        Assert.False(dialog.PackageVersionSelectorForTests.IsEnabled);
    }

    [AvaloniaFact]
    public async Task AStaleVersionResponseCannotReplaceVersionsForTheLatestSelection()
    {
        var catalog = new FakeCatalog();
        var staleVersions = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.VersionOverride = packageId => packageId == "Old.Package"
            ? staleVersions.Task
            : Task.FromResult<IReadOnlyList<string>>(["2.0.0", "1.0.0"]);
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("packages");
        await dialog.SearchPackagesForTestsAsync();

        var oldRequest = dialog.SelectPackageSearchResultForTestsAsync(0);
        await dialog.SelectPackageSearchResultForTestsAsync(1);
        staleVersions.SetResult(["9.0.0"]);
        await oldRequest;

        Assert.Equal("New.Package", dialog.PackageIdForTests);
        Assert.Equal("2.0.0", dialog.PackageVersionForTests);
        Assert.Equal(["2.0.0", "1.0.0"], dialog.PackageVersionsForTests);
        Assert.True(catalog.OldVersionCancellationWasRequested);
    }

    [AvaloniaFact]
    public async Task ADelayedVersionResponseCannotOverwritePackageFieldsEditedByTheUser()
    {
        var catalog = new FakeCatalog();
        var delayedVersions = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.VersionOverride = _ => delayedVersions.Task;
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("packages");
        await dialog.SearchPackagesForTestsAsync();

        var versionsRequest = dialog.SelectPackageSearchResultForTestsAsync(0);
        dialog.SetPackageFieldsForTests("Selected.By.Hand", "7.5.0");
        delayedVersions.SetResult(["9.0.0"]);
        await versionsRequest;

        Assert.Equal("Selected.By.Hand", dialog.PackageIdForTests);
        Assert.Equal("7.5.0", dialog.PackageVersionForTests);
        Assert.Empty(dialog.PackageVersionsForTests);
    }

    [AvaloniaFact]
    public async Task TogglingPrereleaseDuringSearchCancelsOldResultsAndUsesTheNewValue()
    {
        var catalog = new FakeCatalog();
        var stableSearch = new TaskCompletionSource<IReadOnlyList<NuGetPackageSearchResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.SearchOverride = (_, includePrerelease) => includePrerelease
            ? Task.FromResult<IReadOnlyList<NuGetPackageSearchResult>>(
                [new NuGetPackageSearchResult("Prerelease.Package", "2.0.0-beta.1", null, null)])
            : stableSearch.Task;
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("package");

        var oldSearch = dialog.SearchPackagesForTestsAsync();
        dialog.SetIncludePrereleaseForTests(true);
        await catalog.SecondSearchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stableSearch.SetResult([new NuGetPackageSearchResult("Stable.Package", "1.0.0", null, null)]);
        await oldSearch;

        var result = Assert.Single(dialog.PackageSearchResultsForTests);
        Assert.Equal("Prerelease.Package", result.Id);
        Assert.True(catalog.SearchCancellationWasRequested);
        Assert.True(catalog.LastSearchIncludedPrerelease);
    }

    [AvaloniaFact]
    public async Task TogglingPrereleaseDuringVersionLookupClearsTheOldVersions()
    {
        var catalog = new FakeCatalog();
        var delayedVersions = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.VersionOverride = _ => delayedVersions.Task;
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("packages");
        await dialog.SearchPackagesForTestsAsync();

        var staleVersions = dialog.SelectPackageSearchResultForTestsAsync(0);
        dialog.SetIncludePrereleaseForTests(true);
        await catalog.SecondSearchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        delayedVersions.SetResult(["9.0.0-beta.1", "9.0.0"]);
        await staleVersions;

        Assert.Empty(dialog.PackageVersionsForTests);
        Assert.Equal("", dialog.PackageVersionForTests);
        Assert.True(catalog.VersionCancellationWasRequested);
        Assert.True(catalog.LastSearchIncludedPrerelease);
    }

    [AvaloniaFact]
    public async Task ClosingTheDialogCancelsSearchAndRejectsItsLateResults()
    {
        var catalog = new FakeCatalog();
        var delayedSearch = new TaskCompletionSource<IReadOnlyList<NuGetPackageSearchResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.SearchOverride = (_, _) => delayedSearch.Task;
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("late");

        var search = dialog.SearchPackagesForTestsAsync();
        dialog.Show();
        dialog.Close();
        delayedSearch.SetResult([new NuGetPackageSearchResult("Late.Package", "1.0.0", null, null)]);
        await search;

        Assert.Empty(dialog.PackageSearchResultsForTests);
        Assert.True(catalog.SearchCancellationWasRequested);
        Assert.True(catalog.Disposed);
    }

    [AvaloniaFact]
    public async Task ClosingTheDialogCancelsVersionLookupAndRejectsItsLateResults()
    {
        var catalog = new FakeCatalog();
        var delayedVersions = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.VersionOverride = _ => delayedVersions.Task;
        var dialog = CreateDialog(() => catalog);
        await dialog.SearchPackagesForTestsAsync();
        var versions = dialog.SelectPackageSearchResultForTestsAsync(0);
        dialog.Show();
        dialog.Close();
        delayedVersions.SetResult(["9.0.0"]);
        await versions;

        Assert.Empty(dialog.PackageVersionsForTests);
        Assert.True(catalog.VersionCancellationWasRequested);
        Assert.True(catalog.Disposed);
    }

    private ReferencesDialog CreateDialog(Func<INuGetPackageCatalog> catalogFactory)
    {
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, ProjectXml);
        return new ReferencesDialog(projectPath, [], ProjectXml, packageCatalogFactory: catalogFactory);
    }

    private static bool IsInside(PixelRect inner, PixelRect outer) =>
        inner.X >= outer.X
        && inner.Y >= outer.Y
        && inner.Right <= outer.Right
        && inner.Bottom <= outer.Bottom;

    private static string SaveScreenshot(Control control, string fileName)
    {
        var width = (int)Math.Ceiling(control.Bounds.Width);
        var height = (int)Math.Ceiling(control.Bounds.Height);
        var path = Path.Combine(Path.GetTempPath(), fileName);

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        bitmap.Render(control);
        using var file = File.Create(path);
        bitmap.Save(file, new PngBitmapEncoderOptions());

        return path;
    }

    private sealed class FakeCatalog : INuGetPackageCatalog
    {
        private readonly TaskCompletionSource<IReadOnlyList<NuGetPackageSearchResult>> _defaultSearch =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SearchCalls { get; private set; }
        public int VersionCalls { get; private set; }
        public bool SearchCancellationWasRequested { get; private set; }
        public bool LastSearchIncludedPrerelease { get; private set; }
        public bool OldVersionCancellationWasRequested { get; private set; }
        public bool VersionCancellationWasRequested { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource SecondSearchCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string, bool, Task<IReadOnlyList<NuGetPackageSearchResult>>>? SearchOverride { get; set; }
        public Func<string, Task<IReadOnlyList<string>>>? VersionOverride { get; set; }

        public async Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(
            string query, bool includePrerelease, CancellationToken cancellationToken = default)
        {
            SearchCalls++;
            var searchNumber = SearchCalls;
            LastSearchIncludedPrerelease = includePrerelease;
            var searchTask = SearchOverride?.Invoke(query, includePrerelease) ?? _defaultSearch.Task;
            if (SearchOverride is null)
            {
                _defaultSearch.TrySetResult(
                [
                    new NuGetPackageSearchResult("Old.Package", "1.0.0", null, null),
                    new NuGetPackageSearchResult("New.Package", "2.0.0", null, null)
                ]);
            }

            try
            {
                var results = await searchTask;
                SearchCancellationWasRequested |= cancellationToken.IsCancellationRequested;
                return results;
            }
            finally
            {
                if (searchNumber == 2)
                    SecondSearchCompleted.TrySetResult();
            }
        }

        public async Task<IReadOnlyList<string>> GetVersionsAsync(
            string packageId, bool includePrerelease, CancellationToken cancellationToken = default)
        {
            VersionCalls++;
            var versionTask = VersionOverride?.Invoke(packageId)
                ?? Task.FromResult<IReadOnlyList<string>>(["13.0.1"]);
            var versions = await versionTask;
            VersionCancellationWasRequested |= cancellationToken.IsCancellationRequested;
            if (packageId == "Old.Package")
                OldVersionCancellationWasRequested = cancellationToken.IsCancellationRequested;
            return versions;
        }

        public void Dispose() => Disposed = true;
    }
}
