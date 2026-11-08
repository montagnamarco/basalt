using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Basalt.Shell.Controls;

public sealed partial class CodeEditor
{
    private VisualBasicSemanticHighlighting? _semanticHighlighting;
    private bool _semanticContextSubscribed;
    private bool _semanticLifetimeInstalled;
    private int _pendingSemanticContextRefresh;

    private void InstallSemanticHighlighting()
    {
        _semanticHighlighting?.Dispose();
        _semanticHighlighting = null;
        InstallSemanticContextLifetime();
        if (!Path.GetExtension(_document.FilePath).Equals(".vb", StringComparison.OrdinalIgnoreCase))
        {
            UpdateSemanticContextSubscription();
            return;
        }

        var filePath = _document.FilePath;
        _semanticHighlighting = new VisualBasicSemanticHighlighting(_editor,
            (source, token) => _shell.GetEditorNameClassificationsAsync(filePath, source, token),
            () => IdeThemes.IsDark(_theme),
            () => Volatile.Read(ref _pendingSemanticContextRefresh) == 0);
        UpdateSemanticContextSubscription();
    }

    private void InstallSemanticContextLifetime()
    {
        if (_semanticLifetimeInstalled) return;

        _semanticLifetimeInstalled = true;
        AttachedToVisualTree += (_, _) => UpdateSemanticContextSubscription();
        DetachedFromVisualTree += (_, _) => UpdateSemanticContextSubscription();
    }

    private void UpdateSemanticContextSubscription()
    {
        var subscribe = _semanticHighlighting is not null && this.IsAttachedToVisualTree();
        if (subscribe == _semanticContextSubscribed) return;

        _semanticContextSubscribed = subscribe;
        if (subscribe) _shell.SemanticContextChanged += OnSemanticContextChanged;
        else _shell.SemanticContextChanged -= OnSemanticContextChanged;
    }

    private void OnSemanticContextChanged(object? sender, EventArgs arguments)
    {
        // Coalesce notifications from loading a solution or updating several buffers.
        // Mark the context obsolete before posting so an older result cannot win the dispatcher race.
        if (Interlocked.Exchange(ref _pendingSemanticContextRefresh, 1) != 0) return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _pendingSemanticContextRefresh, 0);
            if (_semanticContextSubscribed) _semanticHighlighting?.RefreshContext();
        }, DispatcherPriority.Background);
    }

    private void RefreshFileHighlighting()
    {
        _textMate?.Dispose();
        _textMate = null;
        _editor.SyntaxHighlighting = null;
        ApplySyntaxHighlighting();
        InstallSemanticHighlighting();
    }

    internal IReadOnlyList<(int Start, int Length, string Kind)> SemanticNamesForTests =>
        _semanticHighlighting?.Names ?? [];

    internal Task SemanticRefreshForTests => _semanticHighlighting?.PendingRefresh ?? Task.CompletedTask;
}
