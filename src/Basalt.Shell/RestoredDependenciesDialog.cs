using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell;

internal sealed partial class RestoredDependenciesDialog : Window
{
    private readonly string _projectPath;
    private readonly Func<string, string?, CancellationToken, Task<RestoredPackageSnapshotResult>> _readSnapshot;
    private readonly ComboBox _targets = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox _packages = new();
    private readonly ListBox _dependencies = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _refresh = new();
    private RestoredPackageSnapshot? _snapshot;
    private CancellationTokenSource? _loadCancellation;
    private int _loadGeneration;
    private bool _closed;

    internal RestoredDependenciesDialog(string projectPath,
        Func<string, CancellationToken, Task<RestoredPackageSnapshotResult>>? readSnapshot = null,
        Func<Task<string?>>? chooseSnapshot = null,
        Func<string, string?, CancellationToken, Task<RestoredPackageSnapshotResult>>? readSnapshotWithPath = null)
    {
        _projectPath = projectPath;
        _readSnapshot = readSnapshotWithPath ?? (readSnapshot is null
            ? RestoredPackageSnapshotReader.ReadAsync
            : (path, _, cancellationToken) => readSnapshot(path, cancellationToken));
        _chooseSnapshot = chooseSnapshot ?? ChooseNativeSnapshotAsync;
        Title = Localizer.Get(StringKeys.RestoredDependenciesTitle);
        Width = 760;
        Height = 560;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = BuildContent();

        _targets.SelectionChanged += (_, _) => ShowSelectedTarget();
        _packages.SelectionChanged += (_, _) => ShowSelectedDependencies();
        Opened += (_, _) => RequestSnapshot();
        Closed += (_, _) => CloseSnapshotReader();
    }

    internal Task CurrentLoadForTests { get; private set; } = Task.CompletedTask;
    internal ComboBox TargetSelectorForTests => _targets;
    internal ListBox PackageListForTests => _packages;
    internal Button RefreshButtonForTests => _refresh;
    internal string StatusForTests => _status.Text ?? "";

    private Control BuildContent()
    {
        var content = new Grid
        {
            Margin = new Thickness(12),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto"),
            RowSpacing = 8
        };
        content.Children.Add(new TextBlock
        {
            Text = Localizer.Get(StringKeys.RestoredDependenciesSnapshotNote),
            TextWrapping = TextWrapping.Wrap
        });
        AddRow(content, BuildSnapshotSource(), 1);
        AddRow(content, BuildTargetRow(), 2);
        AddRow(content, BuildPackageLists(), 3);
        AddRow(content, _status, 4);
        AddRow(content, BuildCloseButton(), 5);
        return content;
    }

    private Control BuildTargetRow()
    {
        _refresh.Content = Localizer.Get(StringKeys.RestoredDependenciesRefresh);
        _refresh.Click += (_, _) => RequestSnapshot();
        AutomationProperties.SetName(_refresh, Localizer.Get(StringKeys.RestoredDependenciesRefresh));
        AutomationProperties.SetName(_targets, Localizer.Get(StringKeys.RestoredDependenciesTarget));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = Localizer.Get(StringKeys.RestoredDependenciesTarget),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_targets, 1);
        Grid.SetColumn(_refresh, 2);
        row.Children.Add(_targets);
        row.Children.Add(_refresh);
        return row;
    }

    private Control BuildPackageLists()
    {
        _packages.ItemTemplate = new FuncDataTemplate<RestoredPackage>((package, _) => BuildPackageRow(package));
        _dependencies.ItemTemplate = new FuncDataTemplate<string>((dependency, _) => new TextBlock
        {
            Text = dependency,
            TextWrapping = TextWrapping.Wrap
        });
        AutomationProperties.SetName(_packages, Localizer.Get(StringKeys.RestoredDependenciesPackage));
        AutomationProperties.SetName(_dependencies, Localizer.Get(StringKeys.RestoredDependenciesDependencyList));
        var lists = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,2*,Auto,*"),
            RowSpacing = 6
        };
        lists.Children.Add(BuildColumnRow(
            Localizer.Get(StringKeys.RestoredDependenciesPackage),
            Localizer.Get(StringKeys.RestoredDependenciesVersion),
            Localizer.Get(StringKeys.RestoredDependenciesKind)));
        AddRow(lists, _packages, 1);
        AddRow(lists, new TextBlock { Text = Localizer.Get(StringKeys.RestoredDependenciesDependencyList) }, 2);
        AddRow(lists, _dependencies, 3);
        return lists;
    }

    private static Control BuildPackageRow(RestoredPackage? package)
    {
        if (package is null) return new TextBlock();
        var row = BuildColumnRow(package.Id, package.Version, KindText(package.Kind));
        AutomationProperties.SetName(row, Localizer.Get(StringKeys.RestoredDependenciesPackageSummary,
            package.Id, package.Version, KindText(package.Kind)));
        return row;
    }

    private static Grid BuildColumnRow(string package, string version, string kind)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,140,120") };
        AddColumn(row, package, 0);
        AddColumn(row, version, 1);
        AddColumn(row, kind, 2);
        return row;
    }

    private static void AddColumn(Grid row, string value, int column)
    {
        var text = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4) };
        ToolTip.SetTip(text, value);
        Grid.SetColumn(text, column);
        row.Children.Add(text);
    }

    private Control BuildCloseButton()
    {
        var close = new Button
        {
            Content = Localizer.Get(StringKeys.DialogClose),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true
        };
        close.Click += (_, _) => Close();
        return close;
    }

    private static void AddRow(Grid grid, Control control, int row)
    {
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    private void RequestSnapshot()
    {
        if (_closed) return;
        CurrentLoadForTests = LoadSnapshotAsync();
    }

    private async Task LoadSnapshotAsync()
    {
        var generation = ++_loadGeneration;
        _loadCancellation?.Cancel();
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _loadCancellation = cancellation;
        var selectedTarget = _targets.SelectedItem as string ?? _preferredTarget;
        ClearSnapshot();
        _status.Text = Localizer.Get(StringKeys.RestoredDependenciesLoading);
        try
        {
            var result = await _readSnapshot(_projectPath, _assetsPath, cancellation.Token);
            if (!LoadIsCurrent(generation, cancellation)) return;
            if (result.Snapshot is not { } snapshot)
            {
                _status.Text = UnavailableText(result.UnavailableReason);
                return;
            }

            _snapshot = snapshot;
            var targets = snapshot.Targets.Select(target => target.Name).ToArray();
            _targets.ItemsSource = targets;
            var selectedIndex = Array.IndexOf(targets, selectedTarget);
            if (selectedIndex >= 0) _targets.SelectedIndex = selectedIndex;
            else if (targets.Length > 0) _targets.SelectedIndex = 0;
            else _targets.SelectedIndex = -1;
            if (targets.Length == 0) _status.Text = Localizer.Get(StringKeys.RestoredDependenciesNone);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed && generation == _loadGeneration)
                _status.Text = Localizer.Get(StringKeys.RestoredDependenciesUnreadable);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (LoadIsCurrent(generation, cancellation))
                _status.Text = Localizer.Get(StringKeys.RestoredDependenciesUnreadable);
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation)) _loadCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool LoadIsCurrent(int generation, CancellationTokenSource cancellation) =>
        !_closed && generation == _loadGeneration && !cancellation.IsCancellationRequested
        && ReferenceEquals(_loadCancellation, cancellation);

    private void ClearSnapshot()
    {
        _snapshot = null;
        _targets.ItemsSource = null;
        _packages.ItemsSource = null;
        _dependencies.ItemsSource = null;
    }

    private void ShowSelectedTarget()
    {
        var targetName = _targets.SelectedItem as string;
        if (targetName is not null) _preferredTarget = targetName;
        var target = _snapshot?.Targets.FirstOrDefault(candidate => candidate.Name == targetName);
        _packages.ItemsSource = target?.Packages;
        _dependencies.ItemsSource = null;
        _status.Text = Localizer.Get(StringKeys.RestoredDependenciesPackageCount, target?.Packages.Length ?? 0);
        if (target is { Packages.Length: > 0 }) _packages.SelectedIndex = 0;
    }

    private void ShowSelectedDependencies()
    {
        if (_packages.SelectedItem is not RestoredPackage package)
        {
            _dependencies.ItemsSource = null;
            return;
        }
        _dependencies.ItemsSource = package.Dependencies.Length == 0
            ? [Localizer.Get(StringKeys.RestoredDependenciesNoDependencies)]
            : package.Dependencies.Select(dependency => Localizer.Get(
                StringKeys.RestoredDependenciesDependencySummary, dependency.Id,
                dependency.ResolvedVersion ?? Localizer.Get(StringKeys.RestoredDependenciesUnresolvedDependency),
                dependency.RequestedVersion)).ToArray();
    }

    private void CloseSnapshotReader()
    {
        _closed = true;
        _loadGeneration++;
        _pickerGeneration++;
        _chooseButton.IsEnabled = false;
        _defaultButton.IsEnabled = false;
        _loadCancellation?.Cancel();
        _refresh.IsEnabled = false;
    }

    private static string KindText(RestoredPackageKind kind) => Localizer.Get(kind switch
    {
        RestoredPackageKind.Direct => StringKeys.RestoredDependenciesDirect,
        RestoredPackageKind.Transitive => StringKeys.RestoredDependenciesTransitive,
        RestoredPackageKind.Implicit => StringKeys.RestoredDependenciesImplicit,
        _ => StringKeys.RestoredDependenciesUnknown
    });

    private static string UnavailableText(RestoredPackageSnapshotUnavailableReason reason) => Localizer.Get(reason switch
    {
        RestoredPackageSnapshotUnavailableReason.Missing => StringKeys.RestoredDependenciesMissing,
        RestoredPackageSnapshotUnavailableReason.Unsupported => StringKeys.RestoredDependenciesUnsupported,
        RestoredPackageSnapshotUnavailableReason.NotOwned => StringKeys.RestoredDependenciesNotOwned,
        _ => StringKeys.RestoredDependenciesUnreadable
    });
}
