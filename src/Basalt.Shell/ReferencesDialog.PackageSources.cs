using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell;

public sealed partial class ReferencesDialog
{
    private readonly ComboBox _packageSources = new();
    private readonly TextBlock _packageSourceMessage = new();
    private CancellationTokenSource? _sourceCancellation;
    private CatalogHolder? _sourceCatalog;
    private bool _packageSourcesClosed;
    private int _sourceGeneration;
    private bool HasPackageSource => _packageCatalogFactory is not null || _packageSources.SelectedItem is Uri;

    private Control BuildPackageSourceControls()
    {
        AutomationProperties.SetName(_packageSources, Localizer.Get(StringKeys.ReferencesPackageSource));
        _packageSources.PlaceholderText = Localizer.Get(StringKeys.ReferencesPackageSource);
        _packageSources.IsVisible = _packageCatalogFactory is null;
        _packageSources.SelectionChanged += (_, _) => ChangePackageSource();
        _packageSourceMessage.TextWrapping = TextWrapping.Wrap;
        _packageSourceMessage.Text = Localizer.Get(StringKeys.ReferencesPackageSourceScope);
        _packageSourceMessage.IsVisible = _packageCatalogFactory is null;
        _packageSearchButton.IsEnabled = HasPackageSource;
        return new StackPanel { Spacing = 4, Children = { _packageSources, _packageSourceMessage } };
    }

    private void StartPackageSourceDiscovery()
    {
        if (_packageCatalogFactory is not null || _packageSourcesClosed)
            return;
        _ = DiscoverPackageSourcesAsync();
    }

    private async Task DiscoverPackageSourcesAsync()
    {
        _sourceCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _sourceCancellation = cancellation;
        var generation = ++_sourceGeneration;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_projectPath))!;
            var sources = await _sourceDiscovery(directory, cancellation.Token);
            if (_packageSourcesClosed || generation != _sourceGeneration || cancellation.IsCancellationRequested)
                return;
            _packageSources.ItemsSource = sources;
            if (sources.Count > 0)
                _packageSources.SelectedIndex = 0;
            else
                _packageSourceMessage.Text = Localizer.Get(StringKeys.ReferencesPackageNoSources);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_packageSourcesClosed && generation == _sourceGeneration && !cancellation.IsCancellationRequested)
                _packageSourceMessage.Text = Localizer.Get(StringKeys.ReferencesPackageSourcesFailed);
        }
        finally
        {
            if (ReferenceEquals(_sourceCancellation, cancellation))
                _sourceCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ChangePackageSource()
    {
        _searchGeneration++;
        _versionGeneration++;
        CancelSearchRequest();
        CancelVersionRequest();
        _sourceCatalog?.Retire();
        _sourceCatalog = null;
        _hasSearchedPackages = false;
        _nextPackageSearchSkip = null;
        _loadMorePackages.IsVisible = false;
        _searchResults.Clear();
        _packageSearchResults.ItemsSource = null;
        _packageVersionSelector.ItemsSource = null;
        _packageId.Text = "";
        _packageVersion.Text = "";
        _packageSearchMessage.Text = "";
        _packageSearchButton.IsEnabled = HasPackageSource;
        UpdateLoadVersionsEnabled();
    }

    private CatalogLease AcquirePackageCatalog()
    {
        _sourceCatalog ??= new CatalogHolder(_packageCatalogFactory is not null
            ? _packageCatalogFactory()
            : _sourceCatalogFactory((Uri)_packageSources.SelectedItem!));
        return _sourceCatalog.Acquire();
    }

    private void DisposePackageSources()
    {
        _packageSourcesClosed = true;
        UpdateLoadVersionsEnabled();
        _sourceGeneration++;
        _sourceCancellation?.Cancel();
        _sourceCatalog?.Retire();
        _sourceCatalog = null;
    }

    internal Task DiscoverPackageSourcesForTestsAsync() => DiscoverPackageSourcesAsync();
    internal ComboBox PackageSourcesForTests => _packageSources;
    internal string? PackageSourceMessageForTests => _packageSourceMessage.Text;

    private sealed class CatalogHolder(INuGetPackageCatalog catalog)
    {
        private readonly object _gate = new();
        private int _leases;
        private bool _retired;

        public CatalogLease Acquire()
        {
            lock (_gate)
                _leases++;
            return new CatalogLease(this, catalog);
        }

        public void Retire()
        {
            bool dispose;
            lock (_gate)
            {
                _retired = true;
                dispose = _leases == 0;
            }
            if (dispose)
                catalog.Dispose();
        }

        public void Release()
        {
            bool dispose;
            lock (_gate)
            {
                _leases--;
                dispose = _retired && _leases == 0;
            }
            if (dispose)
                catalog.Dispose();
        }
    }

    private sealed class CatalogLease(CatalogHolder holder, INuGetPackageCatalog catalog) : IDisposable
    {
        public INuGetPackageCatalog Catalog => catalog;
        public void Dispose() => holder.Release();
    }
}
