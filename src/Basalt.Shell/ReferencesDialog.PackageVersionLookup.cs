using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Basalt.Core.Localization;

namespace Basalt.Shell;

public sealed partial class ReferencesDialog
{
    private readonly Button _loadPackageVersions = new();
    private bool _applyingVersionSelection;
    private bool _preserveEnteredVersion;

    private Control BuildPackageVersionRow()
    {
        _loadPackageVersions.Content = Localizer.Get(StringKeys.ReferencesPackageLoadVersions);
        AutomationProperties.SetName(_loadPackageVersions, Localizer.Get(StringKeys.ReferencesPackageLoadVersions));
        _loadPackageVersions.Click += async (_, _) => await LoadEnteredPackageVersionsAsync();
        _packageId.PropertyChanged += HandlePackageVersionFieldChanged;
        _packageVersion.PropertyChanged += HandlePackageVersionFieldChanged;
        UpdateLoadVersionsEnabled();
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { _packageVersionSelector, _loadPackageVersions }
        };
        Grid.SetColumn(_loadPackageVersions, 1);
        return row;
    }

    private void HandlePackageVersionFieldChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.TextProperty || _applyingVersionSelection)
            return;
        _versionGeneration++;
        CancelVersionRequest();
        _packageVersionSelector.ItemsSource = null;
        UpdateLoadVersionsEnabled();
    }

    private void UpdateLoadVersionsEnabled()
    {
        _loadPackageVersions.IsEnabled = !_packageSourcesClosed
            && !_centralPackageManagement && !_centralPackageManagementUncertain
            && HasPackageSource && !string.IsNullOrWhiteSpace(_packageId.Text)
            && _versionCancellation is null;
    }

    private async Task LoadEnteredPackageVersionsAsync()
    {
        if (_packageSourcesClosed || !_loadPackageVersions.IsEnabled)
            return;
        var packageId = (_packageId.Text ?? "").Trim();
        if (packageId.Length == 0)
            return;
        _preserveEnteredVersion = true;
        await FetchPackageVersionsAsync(packageId, selectFirst: false);
    }
}
