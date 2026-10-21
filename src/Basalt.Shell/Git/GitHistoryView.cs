using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell.Controls;
using Basalt.Workspace.SourceControl;

namespace Basalt.Shell.Git;

/// <summary>A file the user chose in the history's detail list.</summary>
internal sealed record HistoryFileRequest(HistoryCommit Commit, CommitFileChange File);

/// <summary>
/// The content of the Git History document: the commit graph above, and below
/// it the files of the selected commit.
/// </summary>
/// <remarks>
/// Everything that talks to git or lays out lanes runs on the thread pool; the
/// results come back to the interface thread in batches, so the newest commits
/// are on screen while a long history is still being read.
/// </remarks>
internal sealed class GitHistoryView : UserControl, IDisposable
{
    /// <summary>Small, so the list paints at once; the rest follow in larger steps.</summary>
    private const int FirstBatchSize = 100;
    private const int BatchSize = 1000;

    private readonly GitHistoryReader _reader;
    private readonly HistoryGraphView _graph = new();
    private readonly ScrollBar _scrollBar;
    private readonly EmptyState _empty;
    private readonly TextBlock _loading;
    private readonly TextBlock _subject;
    private readonly TextBlock _byline;
    private readonly TextBlock _parents;
    private readonly ListBox _files;
    private readonly TextBlock _noFiles;

    private List<HistoryEntry> _entries = [];
    private CancellationTokenSource? _loadCancel;
    private CancellationTokenSource? _filesCancel;
    private IReadOnlyList<CommitFileChange> _fileChanges = [];
    private string? _signature;
    private string? _readError;

    public GitHistoryView(GitHistoryReader reader)
    {
        _reader = reader;

        _scrollBar = new ScrollBar { Orientation = Orientation.Vertical, SmallChange = HistoryGraphView.RowHeight };
        _empty = new EmptyState(Localizer.Get(StringKeys.GitHistoryEmpty), IconKind.History) { IsVisible = false };

        _loading = new TextBlock
        {
            Text = Localizer.Get(StringKeys.GitHistoryLoading),
            FontSize = PanelMetrics.FontSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        }.Themed(TextBlock.ForegroundProperty, "DescriptionForegroundBrush");

        _subject = new TextBlock
        {
            FontSize = PanelMetrics.FontSize,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        _byline = SecondaryLine();
        _parents = SecondaryLine();

        _noFiles = new TextBlock
        {
            Text = Localizer.Get(StringKeys.GitHistoryNoCommit),
            FontSize = PanelMetrics.SecondaryFontSize,
            Margin = new Thickness(Spacing.Normal),
            HorizontalAlignment = HorizontalAlignment.Left
        }.Themed(TextBlock.ForegroundProperty, "DescriptionForegroundBrush");

        _files = new ListBox
        {
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ChangeRow>(
                (row, _) => GitChangesPanel.Row(row), supportsRecycling: false)
        };

        _graph.SetEntries(_entries);
        _graph.ViewportChanged += (_, _) => SyncScrollBar();
        _graph.SelectionChanged += (_, entry) => ShowDetails(entry);
        _scrollBar.ValueChanged += (_, change) => _graph.VerticalOffset = change.NewValue;

        _files.Tapped += (_, tapped) =>
        {
            if (tapped.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
                RequestSelectedFile();
        };

        _files.KeyDown += (_, key) =>
        {
            if (key.Key != Key.Enter) return;

            RequestSelectedFile();
            key.Handled = true;
        };

        Content = BuildLayout();
        UpdateEmpty();
    }

    /// <summary>Raised when the user opens a file of the selected commit.</summary>
    public event EventHandler<HistoryFileRequest>? FileDiffRequested;

    /// <summary>Raised with a sentence to show in the output when reading history fails.</summary>
    public event EventHandler<string>? Failed;

    internal HistoryGraphView Graph => _graph;

    internal IReadOnlyList<HistoryEntry> Entries => _entries;

    /// <summary>The files listed for the selected commit. For the tests.</summary>
    internal IReadOnlyList<ChangeRow> FileRows =>
        (_files.ItemsSource as IEnumerable<ChangeRow>)?.ToList() ?? [];

    internal bool IsLoading { get; private set; }

    internal bool IsShowingEmptyState => _empty.IsVisible;

    /// <summary>The sentence the empty list shows: that there are no commits, or why they could not be read.</summary>
    internal string EmptyMessage => _empty.Message;

    private Control BuildLayout()
    {
        var graphArea = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { _graph, _scrollBar, _empty, _loading }
        };

        Grid.SetColumn(_scrollBar, 1);
        Grid.SetColumnSpan(_empty, 2);
        Grid.SetColumnSpan(_loading, 2);

        var header = new StackPanel
        {
            Margin = new Thickness(Spacing.Normal, Spacing.Normal, Spacing.Normal, Spacing.Tight),
            Spacing = 2,
            Children = { _subject, _byline, _parents }
        };

        var details = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { header, _files, _noFiles }
        };

        Grid.SetRow(_files, 1);
        Grid.SetRow(_noFiles, 1);

        var splitter = new GridSplitter { Height = 4, ResizeDirection = GridResizeDirection.Rows }
            .Themed(GridSplitter.BackgroundProperty, "PanelBorderBrush");

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,220"),
            Children = { graphArea, splitter, details }
        };

        Grid.SetRow(splitter, 1);
        Grid.SetRow(details, 2);

        return root;
    }

    private static TextBlock SecondaryLine() => new TextBlock
    {
        FontSize = PanelMetrics.SecondaryFontSize,
        TextWrapping = TextWrapping.Wrap
    }.Themed(TextBlock.ForegroundProperty, "DescriptionForegroundBrush");

    private void SyncScrollBar()
    {
        _scrollBar.Maximum = _graph.MaxOffset;
        _scrollBar.ViewportSize = _graph.ViewportHeight;
        _scrollBar.LargeChange = Math.Max(HistoryGraphView.RowHeight, _graph.ViewportHeight - HistoryGraphView.RowHeight);
        _scrollBar.Value = _graph.VerticalOffset;
    }

    private void UpdateEmpty()
    {
        _empty.Message = _readError is null
            ? Localizer.Get(StringKeys.GitHistoryEmpty)
            : Localizer.Get(StringKeys.GitHistoryReadFailed, _readError);

        _empty.IsVisible = _entries.Count == 0 && !IsLoading;
    }

    /// <summary>
    /// Reads the history, or, if it is already shown, reads it again only when a
    /// branch, a tag or HEAD has moved since.
    /// </summary>
    /// <remarks>
    /// The first read fills the list while git is still writing. A later one is
    /// collected aside and swapped in whole, so the list the user is reading
    /// does not jump while it is rebuilt. A newer call cancels an older one.
    /// </remarks>
    public async Task LoadAsync()
    {
        _loadCancel?.Cancel();

        var cancel = new CancellationTokenSource();
        var token = cancel.Token;

        _loadCancel = cancel;

        var live = _entries.Count == 0;

        _readError = null;
        IsLoading = true;
        _loading.IsVisible = live;
        UpdateEmpty();

        try
        {
            var signature = await Task.Run(() => _reader.GetSignatureAsync(token), token);

            if (string.Equals(signature, _signature, StringComparison.Ordinal)) return;

            var collected = live ? _entries : new List<HistoryEntry>();

            await Task.Run(() => ReadIntoAsync(collected, live, token), token);

            if (token.IsCancellationRequested) return;

            if (!live) SwapIn(collected);

            _signature = signature;
        }
        catch (OperationCanceledException)
        {
            // A newer load replaced this one.
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            // Said in the list as well as in the output: an empty list that
            // gives no reason reads as a repository without commits.
            _readError = ex.Message;
            Failed?.Invoke(this, $"[git] {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadCancel, cancel))
            {
                IsLoading = false;
                _loading.IsVisible = false;
                UpdateEmpty();
            }
        }
    }

    /// <summary>
    /// Reads the log and lays the lanes out on the calling pool thread, handing
    /// each batch to the interface thread when the list being filled is the one
    /// on screen.
    /// </summary>
    private async Task ReadIntoAsync(List<HistoryEntry> target, bool live, CancellationToken token)
    {
        var layout = new HistoryLaneLayout();

        await foreach (var batch in _reader.ReadAsync(FirstBatchSize, BatchSize, token).ConfigureAwait(false))
        {
            var rows = new List<HistoryEntry>(batch.Count);

            foreach (var commit in batch)
                rows.Add(new HistoryEntry(commit, layout.Add(commit.Node)));

            if (!live)
            {
                target.AddRange(rows);
                continue;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;

                target.AddRange(rows);
                _graph.EntriesAppended();
                UpdateEmpty();
            });
        }
    }

    private void SwapIn(List<HistoryEntry> fresh)
    {
        var kept = _graph.SelectedEntry?.Commit.Sha;

        _entries = fresh;
        _graph.SetEntries(_entries, kept);

        if (_graph.SelectedEntry is null) ShowDetails(null);

        UpdateEmpty();
    }

    /// <summary>Selects a commit by id and shows its files. For the tests.</summary>
    public void SelectCommit(string sha)
    {
        var index = _graph.IndexOf(sha);

        if (index >= 0) _graph.Select(index);
    }

    private void ShowDetails(HistoryEntry? entry)
    {
        _filesCancel?.Cancel();
        _files.ItemsSource = null;

        if (entry is null)
        {
            _subject.Text = "";
            _byline.Text = "";
            _parents.Text = "";
            _noFiles.Text = Localizer.Get(StringKeys.GitHistoryNoCommit);
            _noFiles.IsVisible = true;
            return;
        }

        var commit = entry.Commit;

        _subject.Text = commit.Subject;
        _byline.Text = $"{commit.ShortSha}  ·  {commit.Author}  ·  {commit.When.ToLocalTime():g}";
        _parents.Text = commit.Parents.Count == 0
            ? ""
            : Localizer.Get(StringKeys.GitHistoryParents, string.Join(", ", commit.Parents.Select(p => p[..Math.Min(8, p.Length)])));

        _noFiles.IsVisible = false;

        _ = ShowFilesAsync(commit);
    }

    private async Task ShowFilesAsync(HistoryCommit commit)
    {
        _filesCancel?.Cancel();

        var cancel = new CancellationTokenSource();
        var token = cancel.Token;

        _filesCancel = cancel;

        try
        {
            var files = await Task.Run(() => _reader.GetFilesAsync(commit, token), token);

            if (token.IsCancellationRequested) return;

            var rows = files
                .Select(file => new ChangeRow(new FileChange(file.Path, file.Kind, Staged: false)))
                .ToList();

            _files.ItemsSource = rows;
            _fileChanges = files;

            _noFiles.Text = Localizer.Get(StringKeys.GitHistoryNoFiles);
            _noFiles.IsVisible = rows.Count == 0;
        }
        catch (OperationCanceledException)
        {
            // Another commit was selected before this one's files arrived.
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            _noFiles.Text = Localizer.Get(StringKeys.GitHistoryReadFailed, ex.Message);
            _noFiles.IsVisible = true;
            Failed?.Invoke(this, $"[git] {ex.Message}");
        }
    }

    private void RequestSelectedFile()
    {
        if (_files.SelectedItem is not ChangeRow row) return;
        if (_graph.SelectedEntry is not { } entry) return;

        var file = _fileChanges.FirstOrDefault(f => f.Path == row.Change.Path);

        if (file is not null) FileDiffRequested?.Invoke(this, new HistoryFileRequest(entry.Commit, file));
    }

    /// <summary>Opens the file at a row of the detail list as a click would. For the tests.</summary>
    internal void OpenFileForTests(int index)
    {
        _files.SelectedItem = FileRows[index];
        RequestSelectedFile();
    }

    /// <summary>
    /// Stops reading. Not done when the tab merely leaves the screen: the dock
    /// takes an inactive document out of the visual tree, and a history half
    /// read would stay half read until the next refresh.
    /// </summary>
    public void Dispose()
    {
        _loadCancel?.Cancel();
        _filesCancel?.Cancel();
    }
}
