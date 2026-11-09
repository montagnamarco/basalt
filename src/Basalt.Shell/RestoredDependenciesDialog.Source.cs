using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Basalt.Core.Localization;

namespace Basalt.Shell;

internal sealed partial class RestoredDependenciesDialog
{
    private readonly Func<Task<string?>> _chooseSnapshot;
    private readonly Button _chooseButton = new();
    private readonly Button _defaultButton = new();
    private readonly TextBlock _source = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private string? _assetsPath;
    private string? _preferredTarget;
    private int _pickerGeneration;

    internal Task CurrentPickerForTests { get; private set; } = Task.CompletedTask;
    internal Button ChooseSnapshotButtonForTests => _chooseButton;
    internal Button DefaultSnapshotButtonForTests => _defaultButton;
    internal string? AssetsPathForTests => _assetsPath;
    internal TextBlock SourceForTests => _source;

    private Control BuildSnapshotSource()
    {
        _chooseButton.Content = Localizer.Get(StringKeys.RestoredDependenciesChooseSnapshot);
        _defaultButton.Content = Localizer.Get(StringKeys.RestoredDependenciesUseDefault);
        AutomationProperties.SetAutomationId(_chooseButton, "ChooseSnapshot");
        AutomationProperties.SetAutomationId(_defaultButton, "DefaultSnapshot");
        AutomationProperties.SetName(_chooseButton, Localizer.Get(StringKeys.RestoredDependenciesChooseSnapshot));
        AutomationProperties.SetName(_defaultButton, Localizer.Get(StringKeys.RestoredDependenciesUseDefault));
        _chooseButton.Click += (_, _) => CurrentPickerForTests = ChooseSnapshotAsync();
        _defaultButton.Click += (_, _) => UseDefaultSnapshot();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _chooseButton, _defaultButton }
        };
        UpdateSource();
        return new StackPanel { Spacing = 4, Children = { _source, buttons } };
    }

    private async Task<string?> ChooseNativeSnapshotAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Get(StringKeys.RestoredDependenciesChooseSnapshot),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("project.assets.json") { Patterns = ["project.assets.json"] }]
        });
        return files.Count == 1 ? files[0].TryGetLocalPath() : null;
    }

    private async Task ChooseSnapshotAsync()
    {
        if (_closed) return;
        var generation = ++_pickerGeneration;
        try
        {
            var path = await _chooseSnapshot();
            if (_closed || generation != _pickerGeneration || path is null) return;
            if (!IsValidSnapshotPath(path))
            {
                _status.Text = Localizer.Get(StringKeys.RestoredDependenciesInvalidSource);
                return;
            }
            _assetsPath = path;
            UpdateSource();
            RequestSnapshot();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_closed && generation == _pickerGeneration)
                _status.Text = Localizer.Get(StringKeys.RestoredDependenciesUnreadable);
        }
    }

    private static bool IsValidSnapshotPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        if (path.Length >= 2 && (path[0] is '/' or '\\') && (path[1] is '/' or '\\')) return false;
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || fullPath.StartsWith("//", StringComparison.Ordinal)) return false;
        return Path.GetFileName(fullPath).Equals("project.assets.json", StringComparison.Ordinal);
    }

    private void UseDefaultSnapshot()
    {
        if (_closed) return;
        _pickerGeneration++;
        _assetsPath = null;
        UpdateSource();
        RequestSnapshot();
    }

    private void UpdateSource()
    {
        var path = _assetsPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_projectPath))!, "obj", "project.assets.json");
        var text = Localizer.Get(_assetsPath is null ? StringKeys.RestoredDependenciesDefaultSource : StringKeys.RestoredDependenciesCustomSource, path);
        _source.Text = text;
        ToolTip.SetTip(_source, text);
        AutomationProperties.SetName(_source, text);
    }
}
