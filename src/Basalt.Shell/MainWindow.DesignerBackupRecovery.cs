using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell;

public partial class MainWindow
{
    private Task ShowDesignerBackupRecoveryAsync(Window owner, List<DesignerSaveJournal.Group> remaining)
    {
        var title = Localizer.Get(StringKeys.EditorRecoveryDesignerBackups);
        var list = new ListBox { ItemsSource = BackupLabels(remaining), SelectedIndex = 0 };
        AutomationProperties.SetName(list, title);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var paths = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(paths, Localizer.Get(StringKeys.EditorRecoveryDesignerPaths));
        var pathScroll = new ScrollViewer { Content = paths, MaxHeight = 104 };
        DesignerSaveJournal.Group? SelectedGroup() => list.SelectedIndex >= 0 && list.SelectedIndex < remaining.Count
            ? remaining[list.SelectedIndex]
            : null;
        var dialog = new Window
        {
            Title = title,
            Width = 720,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var restore = new AsyncRelayCommand(async () =>
        {
            if (SelectedGroup() is not { CanRestore: true } group) return;
            var destinations = group.Backups.Select(backup => backup.Destination).ToArray();
            if (ViewModel.OpenDocuments.Any(document => destinations.Any(path => PathIdentity.Same(document.FilePath, path))))
            {
                status.Text = Localizer.Get(StringKeys.EditorRecoveryDesignerOpenFiles);
                return;
            }

            try
            {
                if (!await Task.Run(() => DesignerSaveJournal.Restore(group)))
                {
                    status.Text = Localizer.Get(StringKeys.EditorRecoveryDesignerConflict);
                    return;
                }

                remaining.Remove(group);
                list.ItemsSource = BackupLabels(remaining);
                list.SelectedIndex = remaining.Count == 0 ? -1 : 0;
                status.Text = Localizer.Get(StringKeys.EditorRecoveryDesignerRestored);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                status.Text = Localizer.Get(StringKeys.EditorRecoveryDesignerFailed, exception.Message);
            }
        }, () => SelectedGroup()?.CanRestore == true);
        void RefreshSelection()
        {
            var group = SelectedGroup();
            paths.Text = group is null ? string.Empty : BackupPaths(group);
            pathScroll.IsVisible = group is not null;
            status.Text = group is { CanRestore: false }
                ? Localizer.Get(StringKeys.EditorRecoveryDesignerIncomplete)
                : string.Empty;
            restore.NotifyCanExecuteChanged();
        }

        list.SelectionChanged += (_, _) => RefreshSelection();
        RefreshSelection();
        var restoreButton = new Button
        {
            Name = "RestoreDesignerBackupGroup",
            Content = Localizer.Get(StringKeys.EditorRecoveryDesignerRestore),
            Command = restore,
        };
        var description = new TextBlock
        {
            Text = Localizer.Get(StringKeys.EditorRecoveryDesignerDescription),
            TextWrapping = TextWrapping.Wrap,
        };
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto") };
        layout.Children.Add(description);
        layout.Children.Add(list);
        layout.Children.Add(pathScroll);
        layout.Children.Add(status);
        layout.Children.Add(restoreButton);
        Grid.SetRow(list, 1);
        Grid.SetRow(pathScroll, 2);
        Grid.SetRow(status, 3);
        Grid.SetRow(restoreButton, 4);
        dialog.Content = layout;
        dialog.Closing += (_, args) => args.Cancel = restore.IsRunning;
        // Keep documents closed between the open-document check and the background restore.
        return dialog.ShowDialog(owner);
    }

    private static string[] BackupLabels(IEnumerable<DesignerSaveJournal.Group> groups) => groups
        .Select(group => string.Join(Environment.NewLine, group.Backups.Select(backup => backup.Destination)))
        .ToArray();

    private static string BackupPaths(DesignerSaveJournal.Group group)
    {
        var artifacts = group.Backups
            .SelectMany(backup => new[] { backup.BackupPath, backup.CreationStagePath, backup.ReplacementStagePath })
            .OfType<string>();
        return string.Join(Environment.NewLine, artifacts.Prepend(group.JournalPath)
            .Prepend(Localizer.Get(StringKeys.EditorRecoveryDesignerPaths)));
    }
}
