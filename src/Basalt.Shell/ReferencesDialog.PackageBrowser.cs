using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell;

public sealed partial class ReferencesDialog
{
    private readonly TextBox _packageSearchQuery = new();
    private Button _packageSearchButton = null!;
    private readonly CheckBox _includePrerelease = new();
    private readonly Button _loadMorePackages = new();
    private readonly ListBox _packageSearchResults = new();
    private readonly ComboBox _packageVersionSelector = new();
    private readonly TextBlock _packageSearchMessage = new();
    private ScrollViewer _packageScrollViewer = null!;
    private readonly List<NuGetPackageSearchResult> _searchResults = [];
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _versionCancellation;
    private int _searchGeneration;
    private int _versionGeneration;
    private bool _hasSearchedPackages;
    private bool _updatingSearchSelection;
    private int? _nextPackageSearchSkip;
    private string _searchedPackageQuery = "";
    private bool _searchedIncludePrerelease;
    private const int PackageSearchPageSize = 50;

    private Control BuildPackagesPage()
    {
        _packageSearchQuery.PlaceholderText = Localizer.Get(StringKeys.ReferencesPackageSearchPrompt);
        AutomationProperties.SetName(
            _packageSearchQuery,
            Localizer.Get(StringKeys.ReferencesPackageSearchPrompt));
        _packageSearchQuery.KeyDown += HandlePackageSearchKeyDown;
        _packageSearchQuery.TextChanged += HandlePackageSearchTextChanged;

        _includePrerelease.Content = Localizer.Get(StringKeys.ReferencesPackageIncludePrerelease);
        AutomationProperties.SetName(
            _includePrerelease,
            Localizer.Get(StringKeys.ReferencesPackageIncludePrerelease));
        _includePrerelease.IsCheckedChanged += HandlePrereleaseChanged;

        _packageSearchResults.Height = 92;
        AutomationProperties.SetName(
            _packageSearchResults,
            Localizer.Get(StringKeys.ReferencesPackageBrowse));
        _packageSearchResults.ItemTemplate = new FuncDataTemplate<NuGetPackageSearchResult>((result, _) =>
            new TextBlock
            {
                Text = $"{result.Id} — {result.Version}",
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            });
        _packageSearchResults.SelectionChanged += (_, _) =>
        {
            if (!_updatingSearchSelection && _packageSearchResults.SelectedItem is NuGetPackageSearchResult package)
                _ = LoadPackageVersionsAsync(package);
        };

        _packageVersionSelector.PlaceholderText = Localizer.Get(StringKeys.ReferencesPackageVersionSelect);
        AutomationProperties.SetName(
            _packageVersionSelector,
            Localizer.Get(StringKeys.ReferencesPackageVersionSelect));
        _packageVersionSelector.IsEnabled = !_centralPackageManagement;
        _packageVersion.IsEnabled = !_centralPackageManagement;
        _packageVersionSelector.SelectionChanged += (_, _) =>
        {
            if (_packageVersionSelector.SelectedItem is not string version)
                return;
            _applyingVersionSelection = true;
            try { _packageVersion.Text = version; }
            finally { _applyingVersionSelection = false; }
        };

        _packageSearchMessage.Text = Localizer.Get(StringKeys.ReferencesPackageBrowse);
        _packageSearchMessage.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _packageSearchMessage.Opacity = 0.8;

        _packageSearchButton = new Button { Content = Localizer.Get(StringKeys.ReferencesPackageSearch) };
        AutomationProperties.SetName(
            _packageSearchButton,
            Localizer.Get(StringKeys.ReferencesPackageSearch));
        _packageSearchButton.Click += async (_, _) => await SearchPackagesAsync();

        _loadMorePackages.Content = Localizer.Get(StringKeys.ReferencesPackageLoadMore);
        AutomationProperties.SetName(_loadMorePackages, Localizer.Get(StringKeys.ReferencesPackageLoadMore));
        _loadMorePackages.IsVisible = false;
        _loadMorePackages.Click += async (_, _) => await LoadMorePackagesAsync();

        var searchRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { _packageSearchQuery, _packageSearchButton }
        };
        Grid.SetColumn(_packageSearchButton, 1);

        var add = new Button { Content = Localizer.Get(StringKeys.ReferencesAdd) };
        var remove = new Button
        {
            Content = Localizer.Get(StringKeys.ReferencesRemove),
            Margin = new Thickness(8, 0, 0, 0)
        };
        add.Click += (_, _) => AddPackageFromFields();
        remove.Click += (_, _) => RemoveSelectedPackage();

        var entryRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,110,Auto,Auto"),
            Margin = new Thickness(0, 8, 0, 0)
        };
        Grid.SetColumn(_packageVersion, 1);
        Grid.SetColumn(add, 2);
        Grid.SetColumn(remove, 3);
        entryRow.Children.Add(_packageId);
        entryRow.Children.Add(_packageVersion);
        entryRow.Children.Add(add);
        entryRow.Children.Add(remove);

        _packages.ItemTemplate = new FuncDataTemplate<ProjectReferenceEditor.PackageEntry>((package, _) =>
            new TextBlock
            {
                Text = $"{package.Id} ({package.Version})",
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            });
        AutomationProperties.SetName(_packages, Localizer.Get(StringKeys.ReferencesPackageId));
        _packages.SelectionChanged += (_, _) => SeedPackageEditorFromInstalledSelection();

        var content = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                _packages,
                BuildRestoredDependenciesButton(),
                _packageMessage,
                BuildPackageSourceControls(),
                searchRow,
                _includePrerelease,
                _packageSearchResults,
                _loadMorePackages,
                BuildPackageVersionRow(),
                _packageSearchMessage,
                entryRow
            }
        };

        _packageScrollViewer = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        return _packageScrollViewer;
    }

    private void SeedPackageEditorFromInstalledSelection()
    {
        if (_packages.SelectedItem is not ProjectReferenceEditor.PackageEntry package)
            return;

        _preserveEnteredVersion = true;
        CancelVersionRequest();
        _versionGeneration++;
        _packageVersionSelector.ItemsSource = null;

        _packageId.Text = package.Id;
        _packageVersion.Text = package.Version;
        _packageSearchQuery.Text = package.Id;
    }

    private void HandlePrereleaseChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        CancelSearchRequest();
        CancelVersionRequest();
        _searchGeneration++;
        _versionGeneration++;
        _packageVersionSelector.ItemsSource = null;
        if (!_preserveEnteredVersion)
            _packageVersion.Text = "";
        UpdateLoadVersionsEnabled();

        if (!_hasSearchedPackages)
            return;

        _ = SearchPackagesAsync();
    }

    private void HandlePackageSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_hasSearchedPackages || string.Equals(_packageSearchQuery.Text ?? "", _searchedPackageQuery, StringComparison.Ordinal))
            return;

        _hasSearchedPackages = false;
        _searchGeneration++;
        _versionGeneration++;
        CancelSearchRequest();
        CancelVersionRequest();
        _nextPackageSearchSkip = null;
        _loadMorePackages.IsVisible = false;
        _searchResults.Clear();
        _packageSearchResults.ItemsSource = null;
        _packageVersionSelector.ItemsSource = null;
        _packageSearchMessage.Text = "";
    }

    private async Task SearchPackagesAsync()
    {
        if (!HasPackageSource)
            return;

        _hasSearchedPackages = true;
        _searchedPackageQuery = _packageSearchQuery.Text ?? "";
        _searchedIncludePrerelease = _includePrerelease.IsChecked == true;
        CancelVersionRequest();
        CancelSearchRequest();
        _searchGeneration++;
        _nextPackageSearchSkip = null;
        _loadMorePackages.IsVisible = false;
        _searchResults.Clear();
        _packageSearchResults.ItemsSource = null;
        _packageVersionSelector.ItemsSource = null;
        _packageSearchMessage.Text = "";

        await FetchPackagePageAsync(0);
    }

    private async Task LoadMorePackagesAsync()
    {
        if (_nextPackageSearchSkip is not int skip || !_loadMorePackages.IsEnabled)
            return;

        await FetchPackagePageAsync(skip);
    }

    private async Task FetchPackagePageAsync(int skip)
    {
        var generation = _searchGeneration;
        var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        _loadMorePackages.IsEnabled = false;
        _packageSearchMessage.Text = "";

        try
        {
            using var lease = AcquirePackageCatalog();
            var page = await lease.Catalog.SearchPageAsync(
                _searchedPackageQuery,
                _searchedIncludePrerelease,
                skip,
                PackageSearchPageSize,
                cancellation.Token);

            if (generation != _searchGeneration || cancellation.IsCancellationRequested
                || !string.Equals(_packageSearchQuery.Text ?? "", _searchedPackageQuery, StringComparison.Ordinal)
                || (_includePrerelease.IsChecked == true) != _searchedIncludePrerelease)
                return;

            ApplyPackageSearchPage(page);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (generation == _searchGeneration && !cancellation.IsCancellationRequested)
                _packageSearchMessage.Text = Localizer.Get(StringKeys.ReferencesPackageSourceRequestFailed);
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                _loadMorePackages.IsEnabled = true;
                _searchCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void ApplyPackageSearchPage(NuGetPackageSearchPage page)
    {
        var existingIds = new HashSet<string>(
            _searchResults.Select(package => package.Id),
            StringComparer.OrdinalIgnoreCase);
        foreach (var package in page.Results)
        {
            if (existingIds.Add(package.Id))
                _searchResults.Add(package);
        }

        var selectedPackage = _packageSearchResults.SelectedItem;
        _updatingSearchSelection = true;
        try
        {
            _packageSearchResults.ItemsSource = _searchResults.ToArray();
            _packageSearchResults.SelectedItem = selectedPackage;
        }
        finally
        {
            _updatingSearchSelection = false;
        }

        _nextPackageSearchSkip = page.NextSkip;
        _loadMorePackages.IsVisible = _nextPackageSearchSkip.HasValue;
        if (_searchResults.Count == 0)
            _packageSearchMessage.Text = Localizer.Get(StringKeys.ReferencesPackageNoResults);
    }

    private async Task LoadPackageVersionsAsync(NuGetPackageSearchResult package)
    {
        _preserveEnteredVersion = false;
        CancelVersionRequest();
        _versionGeneration++;
        _packageVersionSelector.ItemsSource = null;
        _packageVersion.Text = "";
        _packageId.Text = package.Id;
        if (_centralPackageManagement)
            return;
        await FetchPackageVersionsAsync(package.Id, selectFirst: true);
    }

    private async Task FetchPackageVersionsAsync(string packageId, bool selectFirst)
    {
        CancelVersionRequest();
        var generation = ++_versionGeneration;
        _packageVersionSelector.ItemsSource = null;
        _packageSearchMessage.Text = "";
        var cancellation = new CancellationTokenSource();
        _versionCancellation = cancellation;
        UpdateLoadVersionsEnabled();
        var initialPackageId = _packageId.Text;
        var initialVersionText = _packageVersion.Text;
        var includePrerelease = _includePrerelease.IsChecked == true;
        bool IsCurrent() => generation == _versionGeneration && !cancellation.IsCancellationRequested
            && string.Equals(_packageId.Text, initialPackageId, StringComparison.Ordinal)
            && string.Equals(_packageVersion.Text, initialVersionText, StringComparison.Ordinal)
            && (_includePrerelease.IsChecked == true) == includePrerelease;

        try
        {
            using var lease = AcquirePackageCatalog();
            var versions = await lease.Catalog.GetVersionsAsync(packageId, includePrerelease, cancellation.Token);
            if (!IsCurrent()) return;
            _packageVersionSelector.ItemsSource = versions;
            if (selectFirst && versions.Count > 0)
                _packageVersionSelector.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (IsCurrent())
                _packageSearchMessage.Text = Localizer.Get(StringKeys.ReferencesPackageSourceRequestFailed);
        }
        finally
        {
            if (ReferenceEquals(_versionCancellation, cancellation))
                _versionCancellation = null;
            cancellation.Dispose();
            UpdateLoadVersionsEnabled();
        }
    }

    private void HandlePackageSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        _ = SearchPackagesAsync();
    }

    private bool HasCentralPackageVersion(string packageId)
    {
        var projectItems = ReadCentralPackageVersionItems(_workingXml);
        var propsPath = FindNearestPackagesProps(_projectPath);
        XElement[]? sharedItems = propsPath is null
            ? []
            : ReadCentralPackageVersionItems(File.ReadAllText(propsPath));
        if (projectItems is null || sharedItems is null) return false;

        var items = projectItems.Concat(sharedItems).ToArray();
        // Update and Remove can cross file boundaries and require evaluated
        // item ordering. A textual Include cannot prove the final item exists.
        if (items.Any(item => IsPackageVersionMutation(item, packageId))) return false;

        return items.Any(item => IsUnconditionalPackageVersion(item, packageId));
    }

    private static XElement[]? ReadCentralPackageVersionItems(string xml)
    {
        try
        {
            return XDocument.Parse(xml).Descendants()
                .Where(item => item.Name.LocalName == "PackageVersion")
                .ToArray();
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static bool IsUnconditionalPackageVersion(XElement item, string packageId)
    {
        if (HasConditionalPackageContext(item)) return false;

        var id = (string?)item.Attribute("Include");
        if (!string.Equals(id, packageId, StringComparison.OrdinalIgnoreCase))
            return false;

        var version = (string?)item.Attribute("Version");
        if (version is not null) return IsLiteralPackageVersion(version);

        var metadata = item.Elements().LastOrDefault(element => element.Name.LocalName == "Version");
        return metadata is not null
            && !HasConditionalPackageContext(metadata)
            && IsLiteralPackageVersion(metadata.Value);
    }

    private static bool IsPackageVersionMutation(XElement item, string packageId) =>
        string.Equals((string?)item.Attribute("Update"), packageId, StringComparison.OrdinalIgnoreCase)
        || string.Equals((string?)item.Attribute("Remove"), packageId, StringComparison.OrdinalIgnoreCase);

    private static bool IsLiteralPackageVersion(string version) =>
        !string.IsNullOrWhiteSpace(version)
        && !version.Contains("$(", StringComparison.Ordinal)
        && !version.Contains("@(", StringComparison.Ordinal);

    private static bool HasConditionalPackageContext(XElement element) =>
        element.AncestorsAndSelf().Any(ancestor =>
            ancestor.Attribute("Condition") is not null
            || ancestor.Name.LocalName is "Choose" or "When" or "Otherwise" or "Target");

    private void CancelSearchRequest()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
    }

    private void CancelVersionRequest()
    {
        _versionCancellation?.Cancel();
        _versionCancellation?.Dispose();
        _versionCancellation = null;
        UpdateLoadVersionsEnabled();
    }

    private void DisposePackageBrowser()
    {
        _searchGeneration++;
        _versionGeneration++;
        CancelSearchRequest();
        CancelVersionRequest();
        DisposePackageSources();
    }

    internal string? PackageSearchMessageForTests => _packageSearchMessage.Text;

    internal Button PackageSearchButtonForTests => _packageSearchButton;

    internal Button LoadMorePackagesButtonForTests => _loadMorePackages;

    internal void SetPackageSearchQueryForTests(string query) => _packageSearchQuery.Text = query;

    internal string? PackageSearchQueryForTests => _packageSearchQuery.Text;

    internal TextBox PackageSearchInputForTests => _packageSearchQuery;

    internal CheckBox IncludePrereleaseToggleForTests => _includePrerelease;

    internal ListBox PackageSearchResultsListForTests => _packageSearchResults;

    internal ComboBox PackageVersionSelectorForTests => _packageVersionSelector;

    internal void SetIncludePrereleaseForTests(bool includePrerelease) =>
        _includePrerelease.IsChecked = includePrerelease;

    internal IReadOnlyList<NuGetPackageSearchResult> PackageSearchResultsForTests => _searchResults;

    internal IReadOnlyList<string> PackageVersionsForTests =>
        _packageVersionSelector.ItemsSource as IReadOnlyList<string> ?? [];

    internal ScrollViewer PackageScrollViewerForTests => _packageScrollViewer;

    internal IReadOnlyList<ProjectReferenceEditor.PackageEntry> InstalledPackagesForTests =>
        ProjectReferenceEditor.GetPackageReferences(_workingXml);

    internal string? PackageIdForTests => _packageId.Text;

    internal string? PackageVersionForTests => _packageVersion.Text;

    internal void SelectInstalledPackageForTests(int index) => _packages.SelectedIndex = index;

    internal void ScrollPackagePageToEndForTests() =>
        _packageScrollViewer.Offset = new Vector(
            0,
            Math.Max(0, _packageScrollViewer.Extent.Height - _packageScrollViewer.Viewport.Height));

    internal async Task SearchPackagesForTestsAsync() => await SearchPackagesAsync();

    internal async Task LoadMorePackagesForTestsAsync() => await LoadMorePackagesAsync();

    internal async Task SelectPackageSearchResultForTestsAsync(int index)
    {
        var package = _searchResults[index];
        await LoadPackageVersionsAsync(package);
    }
}
