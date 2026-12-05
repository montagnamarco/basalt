using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell;

public partial class MainWindow
{
    private async Task ReportEditorRecoveryAsync()
    {
        if (ViewModel.EditorRecoveryDirectory is not { } directory) return;

        var (recoverable, groups) = await Task.Run(() =>
        {
            DesignerSaveJournal.CleanPublishedBackups(directory);
            return (EditorRecoveryCheckpoint.FindRecoverable(directory), DesignerSaveJournal.FindGroups(directory));
        });
        if (!IsVisible || (recoverable.Count == 0 && groups.Count == 0)) return;

        foreach (var backup in groups.SelectMany(group => group.Backups).Where(backup => File.Exists(backup.BackupPath)))
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorRecoveryDesignerBackup, backup.Destination, backup.BackupPath));

        if (recoverable.Count != 0)
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorRecoveryFound));
        foreach (var candidate in recoverable)
        {
            var key = candidate.DiskMatchesBaseline
                ? StringKeys.EditorRecoveryMatching
                : StringKeys.EditorRecoveryConflict;
            ViewModel.WriteOutput(Localizer.Get(key, candidate.Revision.FilePath, candidate.CheckpointPath));
        }

        ShowTool(_factory.Output);
        var pendingGroups = groups.ToList();
        if (recoverable.Count != 0)
            ShowEditorRecovery(recoverable, pendingGroups);
        else
            await ShowDesignerBackupRecoveryAsync(this, pendingGroups);
    }

    private void ShowEditorRecovery(IReadOnlyList<EditorRecoveryCheckpoint.Recoverable> snapshots,
        List<DesignerSaveJournal.Group> groups)
    {
        var title = Localizer.Get(StringKeys.EditorRecoveryTitle);
        var recoverable = snapshots.ToList();
        var list = new ListBox { ItemsSource = RecoveryLabels(recoverable), SelectedIndex = 0 };
        AutomationProperties.SetName(list, title);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = new Window
        {
            Title = title,
            Width = 620,
            Height = 300,
            MinWidth = 560,
            MinHeight = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var export = new AsyncRelayCommand(async () =>
        {
            if (list.SelectedIndex >= 0)
                await ExportEditorRecoveryAsync(dialog, recoverable[list.SelectedIndex], status);
        }, () => list.SelectedIndex >= 0);
        var restore = new AsyncRelayCommand(async () =>
        {
            if (list.SelectedIndex >= 0)
                await RestoreEditorRecoveryAsync(recoverable[list.SelectedIndex], status);
        }, () => list.SelectedIndex >= 0 && recoverable[list.SelectedIndex].DiskMatchesBaseline);
        var compare = new AsyncRelayCommand(async () =>
        {
            if (list.SelectedIndex >= 0)
                await CompareEditorRecoveryAsync(dialog, recoverable[list.SelectedIndex].Revision);
        }, () => list.SelectedIndex >= 0);
        var discard = new AsyncRelayCommand(async () =>
        {
            if (list.SelectedIndex < 0) return;

            var candidate = recoverable[list.SelectedIndex];
            if (!await DiscardEditorRecoveryAsync(dialog, candidate, status)) return;

            list.SelectedIndex = -1;
            recoverable.Remove(candidate);
            list.ItemsSource = RecoveryLabels(recoverable);
            if (recoverable.Count == 0) dialog.Close();
        }, () => list.SelectedIndex >= 0);
        list.SelectionChanged += (_, _) =>
        {
            export.NotifyCanExecuteChanged();
            restore.NotifyCanExecuteChanged();
            compare.NotifyCanExecuteChanged();
            discard.NotifyCanExecuteChanged();
        };
        var restoreButton = new Button
        {
            Name = "RestoreEditorRecovery",
            Content = Localizer.Get(StringKeys.EditorRecoveryRestore),
            Command = restore,
        };
        var exportButton = new Button
        {
            Name = "ExportEditorRecoveryCopy",
            Content = Localizer.Get(StringKeys.MenuFileSaveCopy),
            Command = export,
        };
        var compareButton = new Button
        {
            Name = "CompareEditorRecovery",
            Content = Localizer.Get(StringKeys.EditorRecoveryCompare),
            Command = compare,
        };
        var discardButton = new Button
        {
            Name = "DiscardEditorRecovery",
            Content = Localizer.Get(StringKeys.EditorRecoveryDiscard),
            Command = discard,
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { compareButton, restoreButton, exportButton, discardButton },
        };
        if (groups.Count != 0)
        {
            var designerBackups = new Button
            {
                Name = "OpenDesignerBackupRecovery",
                Content = Localizer.Get(StringKeys.EditorRecoveryDesignerBackups),
            };
            designerBackups.Click += (_, _) => Guarded.Run(async () =>
            {
                await ShowDesignerBackupRecoveryAsync(dialog, groups);
                designerBackups.IsVisible = groups.Count != 0;
            }, ViewModel.WriteOutput, "editor");
            actions.Children.Add(designerBackups);
        }
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto,Auto") };
        layout.Children.Add(list);
        layout.Children.Add(status);
        layout.Children.Add(actions);
        Grid.SetRow(status, 1);
        Grid.SetRow(actions, 2);
        dialog.Content = layout;
        if (groups.Count != 0)
            _ = dialog.ShowDialog(this);
        else
            dialog.Show(this);
    }

    private static string[] RecoveryLabels(IEnumerable<EditorRecoveryCheckpoint.Recoverable> recoverable) =>
        recoverable.Select(candidate => candidate.DiskMatchesBaseline
            ? candidate.Revision.FilePath
            : Localizer.Get(StringKeys.EditorRecoverySourceChanged, candidate.Revision.FilePath)).ToArray();

    private async Task<bool> DiscardEditorRecoveryAsync(Window owner,
        EditorRecoveryCheckpoint.Recoverable candidate, TextBlock status)
    {
        var confirmed = await ConfirmDeleteAsync(Localizer.Get(StringKeys.EditorRecoveryDiscard),
            Localizer.Get(StringKeys.EditorRecoveryDiscardConfirm, candidate.Revision.FilePath), owner);
        if (!confirmed) return false;

        try
        {
            if (await Task.Run(() => EditorRecoveryCheckpoint.TryDiscard(candidate))) return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(exception.Message);
        }

        status.Text = Localizer.Get(StringKeys.EditorRecoveryDiscardUnavailable);
        return false;
    }

    private static async Task CompareEditorRecoveryAsync(Window owner, EditorRecoveryCheckpoint.Revision revision)
    {
        var titleKey = StringKeys.EditorRecoveryCompareDiskTitle;
        string before;
        try
        {
            before = await File.ReadAllTextAsync(revision.FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            before = revision.Baseline;
            titleKey = StringKeys.EditorRecoveryCompareBaselineTitle;
        }

        var fileName = Path.GetFileName(revision.FilePath);
        var (lines, note) = await BuildDocumentDiffAsync(fileName, before, revision.Text);
        if (!owner.IsVisible) return;

        await CreateDocumentDiffWindow(Localizer.Get(titleKey, fileName), lines, note).ShowDialog(owner);
    }

    private async Task RestoreEditorRecoveryAsync(EditorRecoveryCheckpoint.Recoverable candidate, TextBlock status)
    {
        try
        {
            if (await ViewModel.TryRestoreEditorRevisionAsync(candidate))
            {
                status.Text = Localizer.Get(StringKeys.EditorRecoveryRestored);
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ViewModel.WriteOutput(exception.Message);
        }

        status.Text = Localizer.Get(StringKeys.EditorRecoveryRestoreConflict);
    }

    private async Task ExportEditorRecoveryAsync(Window owner,
        EditorRecoveryCheckpoint.Recoverable candidate, TextBlock status)
    {
        var revision = candidate.Revision;
        var copy = new EditorDocumentViewModel(revision.FilePath, revision.Text);
        try
        {
            var destination = await PickDocumentCopyPathAsync(copy, owner);
            if (destination is null) return;

            await copy.WriteCopyAsync(destination);
            status.Text = Localizer.Get(StringKeys.StatusDocumentCopySaved, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = Localizer.Get(StringKeys.EditorRecoveryExportFailed, exception.Message);
        }
    }
}
