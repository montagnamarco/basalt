using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Dock.Model.Mvvm.Controls;

namespace Basalt.Shell.Git;

/// <summary>
/// A diff in a document tab: closable, one per <see cref="GitDiffKey"/>, shown
/// where the editors are.
/// </summary>
internal sealed class GitDiffDocument : Document
{
    private readonly Func<Task<string>> _load;
    private readonly TextBlock _watchNote;
    private int _generation;

    public GitDiffDocument(GitDiffKey key, Func<Task<string>> load)
    {
        Key = key;
        _load = load;
        Id = key.DockId;
        Title = key.Title;
        View = new DiffView();

        // The view builds only the lines on screen, against the scroll viewer
        // it sits in; both directions, since a diff line is not wrapped.
        var scroller = new ScrollViewer
        {
            Content = View,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        _watchNote = new TextBlock
        {
            FontSize = PanelMetrics.FontSize,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(Spacing.Normal, Spacing.Small),
            IsVisible = false
        }.Themed(TextBlock.ForegroundProperty, "WarningForegroundBrush");

        DockPanel.SetDock(_watchNote, Avalonia.Controls.Dock.Top);

        Host = new DockPanel { Children = { _watchNote, scroller } };
    }

    public GitDiffKey Key { get; }

    /// <summary>
    /// The view that holds the lines. Not named Content: Dock binds a dockable's
    /// Content by name in more than one place and a control has only one
    /// parent (see DatabaseDocument).
    /// </summary>
    public DiffView View { get; }

    /// <summary>What the tab shows: <see cref="View"/> inside the scroll viewer that scrolls it, under the note about the file watch.</summary>
    public Control Host { get; }

    /// <summary>The note above the diff saying it will not follow the disk, or null when it does.</summary>
    internal string? WatchNote => _watchNote.IsVisible ? _watchNote.Text : null;

    /// <summary>The diff text now on show, or null before the first read.</summary>
    public string? ShownText { get; private set; }

    /// <summary>
    /// Tells the user that the tab cannot follow the disk, or takes the note
    /// away once it can.
    /// </summary>
    /// <param name="reason">Why the files could not be watched, or null when they are.</param>
    /// <remarks>
    /// The diff itself stays as it was read: staging or committing from the IDE
    /// still brings it up to date, and the note says what is missing.
    /// </remarks>
    public void ShowWatchFailure(string? reason)
    {
        _watchNote.Text = reason is null ? null : Localizer.Get(StringKeys.GitDiffNotWatched, reason);
        _watchNote.IsVisible = reason is not null;
    }

    /// <summary>
    /// Reads the diff again and shows it if it changed.
    /// </summary>
    /// <remarks>
    /// Left alone when the text is the same: replacing a view's lines puts its
    /// scroll position back at the top, and a save that did not touch this file
    /// should not move what the user is reading. Of two overlapping reads only
    /// the newest is shown, since the older one may finish last. A read that
    /// failed says so in the tab, and the exception goes on to the caller to be
    /// reported: an empty tab would read as "no changes".
    /// </remarks>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        string text;

        try
        {
            text = await _load().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            if (generation == _generation)
            {
                ShownText = null;
                View.ShowError(Localizer.Get(StringKeys.GitDiffFailed, ex.Message));
            }

            throw;
        }

        if (generation != _generation) return;
        if (text == ShownText) return;

        // Read off the interface thread: a diff of a generated file has tens of
        // thousands of lines, and splitting them is not free.
        var lines = await Task.Run(() => DiffView.Parse(text)).ConfigureAwait(true);

        if (generation != _generation) return;

        ShownText = text;
        View.Show(lines);
    }
}
