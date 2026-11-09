using Avalonia.Headless.XUnit;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class ReferencesPackageSourcesTests
{
    private static readonly Uri First = new("https://first.invalid/index.json");
    private static readonly Uri Second = new("https://second.invalid/index.json");

    [AvaloniaFact]
    public async Task SwitchingSourceRejectsOldSearchAndDefersDisposalUntilItSettles()
    {
        var delayed = new TaskCompletionSource<NuGetPackageSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Catalog { Page = (_, _) => delayed.Task };
        var second = new Catalog { Page = (_, _) => Task.FromResult(Page("Second")) };
        var dialog = CreateDialog(first, second);
        await dialog.DiscoverPackageSourcesForTestsAsync();
        var old = dialog.SearchPackagesForTestsAsync();
        dialog.PackageSourcesForTests.SelectedIndex = 1;
        Assert.False(first.Disposed);
        await dialog.SearchPackagesForTestsAsync();
        delayed.SetResult(Page("Old"));
        await old;
        Assert.Equal("Second", Assert.Single(dialog.PackageSearchResultsForTests).Id);
        Assert.True(first.Disposed);
        Assert.False(second.Disposed);
    }

    [AvaloniaFact]
    public async Task SwitchingSourceRejectsOldPageAndVersion()
    {
        var page = new TaskCompletionSource<NuGetPackageSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var versions = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Catalog
        {
            Page = (_, skip) => skip == 0 ? Task.FromResult(new NuGetPackageSearchPage([new("First", "1", null, null)], 50)) : page.Task,
            Versions = versions.Task
        };
        var second = new Catalog { Page = (_, _) => Task.FromResult(Page("Second")), Versions = Task.FromResult<IReadOnlyList<string>>(["2"]) };
        var dialog = CreateDialog(first, second);
        await dialog.DiscoverPackageSourcesForTestsAsync();
        await dialog.SearchPackagesForTestsAsync();
        var oldPage = dialog.LoadMorePackagesForTestsAsync();
        var oldVersions = dialog.SelectPackageSearchResultForTestsAsync(0);
        dialog.PackageSourcesForTests.SelectedIndex = 1;
        await dialog.SearchPackagesForTestsAsync();
        await dialog.SelectPackageSearchResultForTestsAsync(0);
        page.SetResult(Page("Stale"));
        versions.SetResult(["9"]);
        await Task.WhenAll(oldPage, oldVersions);
        Assert.Equal("Second", Assert.Single(dialog.PackageSearchResultsForTests).Id);
        Assert.Equal(["2"], dialog.PackageVersionsForTests);
        Assert.True(first.Disposed);
    }

    [AvaloniaFact]
    public async Task FailedOrEmptyDiscoveryNeverCreatesDefaultCatalogOrShowsFailureDetails()
    {
        var calls = 0;
        var dialog = new ReferencesDialog(Path.Combine(Path.GetTempPath(), "project.vbproj"), [], "<Project />",
            sourceDiscovery: (_, _) => throw new InvalidOperationException("secret"),
            sourceCatalogFactory: _ => { calls++; return new Catalog(); });
        await dialog.DiscoverPackageSourcesForTestsAsync();
        await dialog.SearchPackagesForTestsAsync();
        Assert.Equal(0, calls);
        Assert.DoesNotContain("secret", dialog.PackageSourceMessageForTests);
        Assert.False(dialog.PackageSearchButtonForTests.IsEnabled);
    }

    [AvaloniaFact]
    public async Task ClosingWhileSearchIsPendingDefersDisposalAndRejectsItsResult()
    {
        var delayed = new TaskCompletionSource<NuGetPackageSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Catalog { Page = (_, _) => delayed.Task };
        var dialog = CreateDialog(first, new Catalog());
        dialog.Show();
        await dialog.DiscoverPackageSourcesForTestsAsync();
        var search = dialog.SearchPackagesForTestsAsync();
        dialog.Close();
        Assert.False(first.Disposed);
        delayed.SetResult(Page("Late"));
        await search;
        Assert.Empty(dialog.PackageSearchResultsForTests);
        Assert.True(first.Disposed);
    }

    private static ReferencesDialog CreateDialog(Catalog first, Catalog second) =>
        new(Path.Combine(Path.GetTempPath(), "project.vbproj"), [], "<Project />",
            sourceDiscovery: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([First, Second]),
            sourceCatalogFactory: source => source == First ? first : second);

    private static NuGetPackageSearchPage Page(string id) => new([new(id, "1", null, null)], null);

    private sealed class Catalog : INuGetPackageCatalog
    {
        public Func<string, int, Task<NuGetPackageSearchPage>> Page { get; init; } = (_, _) => Task.FromResult(ReferencesPackageSourcesTests.Page("Default"));
        public Task<IReadOnlyList<string>> Versions { get; init; } = Task.FromResult<IReadOnlyList<string>>([]);
        public bool Disposed { get; private set; }
        public Task<IReadOnlyList<NuGetPackageSearchResult>> SearchAsync(string query, bool includePrerelease, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NuGetPackageSearchResult>>([]);
        public Task<NuGetPackageSearchPage> SearchPageAsync(string query, bool includePrerelease, int skip, int take, CancellationToken cancellationToken = default) => Page(query, skip);
        public Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, bool includePrerelease, CancellationToken cancellationToken = default) => Versions;
        public void Dispose() => Disposed = true;
    }
}
