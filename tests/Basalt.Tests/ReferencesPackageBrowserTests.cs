using Avalonia.Automation;
using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class ReferencesPackageBrowserTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-package-browser-").FullName;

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
    public void ConstructingTheDialogDoesNotCreateOrQueryTheCatalog()
    {
        var factoryCalls = 0;
        var dialog = CreateDialog(() =>
        {
            factoryCalls++;
            return new FakePackageCatalog();
        });

        Assert.Equal(0, factoryCalls);
        Assert.Contains(
            ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests),
            package => package.Id == "Newtonsoft.Json" && package.Version == "13.0.1");
    }

    [AvaloniaFact]
    public async Task SearchSelectsAnExplicitVersionAndStagesThePackageReference()
    {
        var catalog = new FakePackageCatalog
        {
            SearchResults = [new NuGetPackageSearchResult("Humanizer", "3.0.0", "Strings", "Humanizer team")],
            Versions = ["3.0.0", "2.14.1"]
        };
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("humanizer");
        dialog.SetIncludePrereleaseForTests(true);

        await dialog.SearchPackagesForTestsAsync();
        await dialog.SelectPackageSearchResultForTestsAsync(0);

        Assert.Equal("humanizer", catalog.LastSearchQuery);
        Assert.True(catalog.LastSearchIncludedPrerelease);
        Assert.Equal("Humanizer", catalog.LastVersionPackageId);
        Assert.True(catalog.LastVersionsIncludedPrerelease);
        Assert.Equal(["3.0.0", "2.14.1"], dialog.PackageVersionsForTests);

        dialog.AddPackageFromFields();

        Assert.Contains(
            ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests),
            package => package.Id == "Humanizer" && package.Version == "3.0.0");
        Assert.Contains(
            ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests),
            package => package.Id == "Newtonsoft.Json" && package.Version == "13.0.1");
    }

    [AvaloniaFact]
    public async Task AStaleSearchCannotReplaceTheLatestResultsEvenWhenItIgnoresCancellation()
    {
        var catalog = new FakePackageCatalog();
        var staleSearch = new TaskCompletionSource<IReadOnlyList<NuGetPackageSearchResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.SearchOverride = query => query == "old"
            ? staleSearch.Task
            : Task.FromResult<IReadOnlyList<NuGetPackageSearchResult>>(
                [new NuGetPackageSearchResult("Current.Package", "1.0.0", null, null)]);
        var dialog = CreateDialog(() => catalog);

        dialog.SetPackageSearchQueryForTests("old");
        var oldRequest = dialog.SearchPackagesForTestsAsync();
        dialog.SetPackageSearchQueryForTests("current");
        await dialog.SearchPackagesForTestsAsync();
        staleSearch.SetResult([new NuGetPackageSearchResult("Stale.Package", "9.0.0", null, null)]);
        await oldRequest;

        var result = Assert.Single(dialog.PackageSearchResultsForTests);
        Assert.Equal("Current.Package", result.Id);
        Assert.True(catalog.LastSearchCancellationWasRequested);
    }

    [AvaloniaFact]
    public async Task LoadingMoreAppendsUniquePackagesAndCanSelectALaterPackage()
    {
        var catalog = new FakePackageCatalog
        {
            Versions = ["2.0.0"],
            PageOverride = (_, _, skip) => Task.FromResult(skip == 0
                ? new NuGetPackageSearchPage([new("First.Package", "1.0.0", null, null)], 50)
                : new NuGetPackageSearchPage(
                    [new("FIRST.PACKAGE", "1.0.0", null, null), new("Later.Package", "2.0.0", null, null)], null))
        };
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("package");

        await dialog.SearchPackagesForTestsAsync();
        Assert.True(dialog.LoadMorePackagesButtonForTests.IsVisible);
        Assert.Equal(Localizer.Get(StringKeys.ReferencesPackageLoadMore),
            AutomationProperties.GetName(dialog.LoadMorePackagesButtonForTests));
        dialog.PackageSearchResultsListForTests.SelectedIndex = 0;
        await dialog.LoadMorePackagesForTestsAsync();
        Assert.Equal("First.Package", ((NuGetPackageSearchResult)dialog.PackageSearchResultsListForTests.SelectedItem!).Id);
        dialog.PackageSearchResultsListForTests.SelectedIndex = 1;
        dialog.AddPackageFromFields();

        Assert.Equal([0, 50], catalog.RequestedOffsets);
        Assert.Equal(["First.Package", "Later.Package"], dialog.PackageSearchResultsForTests.Select(package => package.Id));
        Assert.False(dialog.LoadMorePackagesButtonForTests.IsVisible);
        Assert.Contains(dialog.InstalledPackagesForTests, package => package.Id == "Later.Package" && package.Version == "2.0.0");
    }

    [AvaloniaFact]
    public async Task AStaleLaterPageCannotAppendAfterANewSearch()
    {
        var delayedPage = new TaskCompletionSource<NuGetPackageSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new FakePackageCatalog
        {
            PageOverride = (query, _, skip) => skip > 0
                ? delayedPage.Task
                : Task.FromResult(query == "old"
                    ? new NuGetPackageSearchPage([new("Old.Package", "1.0.0", null, null)], 50)
                    : new NuGetPackageSearchPage([new("Current.Package", "1.0.0", null, null)], null))
        };
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("old");
        await dialog.SearchPackagesForTestsAsync();
        var stalePage = dialog.LoadMorePackagesForTestsAsync();

        dialog.SetPackageSearchQueryForTests("current");
        await dialog.SearchPackagesForTestsAsync();
        delayedPage.SetResult(new NuGetPackageSearchPage([new("Stale.Package", "1.0.0", null, null)], null));
        await stalePage;

        Assert.Equal("Current.Package", Assert.Single(dialog.PackageSearchResultsForTests).Id);
        Assert.True(catalog.LastSearchCancellationWasRequested);
        Assert.False(dialog.LoadMorePackagesButtonForTests.IsVisible);
    }

    [AvaloniaFact]
    public async Task ChangingPrereleaseDuringALaterPageRestartsAtTheFirstPage()
    {
        var delayedPage = new TaskCompletionSource<NuGetPackageSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prereleaseSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new FakePackageCatalog
        {
            PageOverride = (_, includePrerelease, skip) =>
            {
                if (skip > 0)
                    return delayedPage.Task;

                if (includePrerelease)
                {
                    prereleaseSearch.SetResult();
                    return Task.FromResult(new NuGetPackageSearchPage([new("Preview.Package", "2.0.0-beta", null, null)], null));
                }

                return Task.FromResult(new NuGetPackageSearchPage([new("Stable.Package", "1.0.0", null, null)], 50));
            }
        };
        var dialog = CreateDialog(() => catalog);
        dialog.SetPackageSearchQueryForTests("package");
        await dialog.SearchPackagesForTestsAsync();
        var stalePage = dialog.LoadMorePackagesForTestsAsync();
        dialog.SetIncludePrereleaseForTests(true);
        await prereleaseSearch.Task.WaitAsync(TimeSpan.FromSeconds(5));
        delayedPage.SetResult(new NuGetPackageSearchPage([new("Stale.Package", "1.0.0", null, null)], null));
        await stalePage;

        Assert.Equal([0, 50, 0], catalog.RequestedOffsets);
        Assert.Equal("Preview.Package", Assert.Single(dialog.PackageSearchResultsForTests).Id);
        Assert.True(catalog.LastSearchCancellationWasRequested);
    }

    private ReferencesDialog CreateDialog(Func<INuGetPackageCatalog> catalogFactory)
    {
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, ProjectXml);
        return new ReferencesDialog(projectPath, [], ProjectXml, packageCatalogFactory: catalogFactory);
    }

    private sealed class FakePackageCatalog : INuGetPackageCatalog
    {
        public IReadOnlyList<NuGetPackageSearchResult> SearchResults { get; init; } = [];
        public IReadOnlyList<string> Versions { get; init; } = [];
        public string? LastSearchQuery { get; private set; }
        public bool LastSearchIncludedPrerelease { get; private set; }
        public string? LastVersionPackageId { get; private set; }
        public bool LastVersionsIncludedPrerelease { get; private set; }
        public bool LastSearchCancellationWasRequested { get; private set; }
        public Func<string, Task<IReadOnlyList<NuGetPackageSearchResult>>>? SearchOverride { get; set; }
        public Func<string, bool, int, Task<NuGetPackageSearchPage>>? PageOverride { get; init; }
        public List<int> RequestedOffsets { get; } = [];

        public async Task<NuGetPackageSearchPage> SearchPageAsync(
            string query, bool includePrerelease, int skip, int take, CancellationToken cancellationToken = default)
        {
            RequestedOffsets.Add(skip);
            if (PageOverride is null)
                return new NuGetPackageSearchPage(await SearchAsync(query, includePrerelease, cancellationToken), null);

            var page = await PageOverride(query, includePrerelease, skip);
            LastSearchCancellationWasRequested |= cancellationToken.IsCancellationRequested;
            return page;
        }

        public async Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(
            string query, bool includePrerelease, CancellationToken cancellationToken = default)
        {
            LastSearchQuery = query;
            LastSearchIncludedPrerelease = includePrerelease;
            var task = SearchOverride?.Invoke(query) ?? Task.FromResult(SearchResults);
            var result = await task;
            LastSearchCancellationWasRequested |= cancellationToken.IsCancellationRequested;
            return result;
        }

        public Task<IReadOnlyList<string>> GetVersionsAsync(
            string packageId, bool includePrerelease, CancellationToken cancellationToken = default)
        {
            LastVersionPackageId = packageId;
            LastVersionsIncludedPrerelease = includePrerelease;
            return Task.FromResult(Versions);
        }

        public void Dispose()
        {
        }
    }
}
