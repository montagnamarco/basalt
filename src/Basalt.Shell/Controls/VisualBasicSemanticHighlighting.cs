using Avalonia;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;

namespace Basalt.Shell.Controls;

/// <summary>Applies Roslyn names only to the unchanged editor buffer that requested them.</summary>
internal sealed class VisualBasicSemanticHighlighting : IDisposable
{
    private readonly TextEditor _editor;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<(int Start, int Length, string Kind)>>> _classify;
    private readonly VisualBasicNameColorizer _colorizer;
    private readonly Func<bool> _contextCurrent;
    private CancellationTokenSource? _request;
    private int _generation;
    private bool _attached;
    private bool _disposed;

    internal VisualBasicSemanticHighlighting(TextEditor editor,
        Func<string, CancellationToken, Task<IReadOnlyList<(int Start, int Length, string Kind)>>> classify,
        Func<bool> darkTheme, Func<bool>? contextCurrent = null)
    {
        _editor = editor;
        _classify = classify;
        _contextCurrent = contextCurrent ?? (() => true);
        _colorizer = new VisualBasicNameColorizer(darkTheme);
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        _editor.AttachedToVisualTree += OnAttached;
        _editor.DetachedFromVisualTree += OnDetached;
        _editor.TextChanged += OnTextChanged;
        if (_editor.IsAttachedToVisualTree())
        {
            _attached = true;
            QueueRefresh(debounce: false);
        }
    }

    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;
    internal IReadOnlyList<(int Start, int Length, string Kind)> Names => _colorizer.Names;

    internal void RefreshContext() => QueueRefresh(debounce: true);

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs arguments)
    {
        _attached = true;
        QueueRefresh(debounce: false);
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs arguments)
    {
        _attached = false;
        InvalidateRequest();
    }

    private void OnTextChanged(object? sender, EventArgs arguments) => QueueRefresh(debounce: true);

    private void QueueRefresh(bool debounce)
    {
        InvalidateRequest();
        if (!_attached || _disposed) return;

        _request = new CancellationTokenSource();
        var token = _request.Token;
        PendingRefresh = RefreshAsync(_generation, _editor.Document, _editor.Document.Version,
            _editor.Text, token, debounce);
    }

    private async Task RefreshAsync(int generation, TextDocument document, ITextSourceVersion version,
        string source, CancellationToken token, bool debounce)
    {
        try
        {
            if (debounce) await Task.Delay(150, token).ConfigureAwait(true);

            var names = await Task.Run(async () =>
            {
                var classified = await _classify(source, token).ConfigureAwait(false);
                return classified
                    .Where(name => name.Start >= 0 && name.Length > 0
                        && name.Start <= source.Length && name.Length <= source.Length - name.Start)
                    .OrderBy(name => name.Start)
                    .ToArray();
            }, token).ConfigureAwait(true);

            if (token.IsCancellationRequested || generation != _generation || !_attached || _disposed || !_contextCurrent()
                || !ReferenceEquals(document, _editor.Document) || version != _editor.Document.Version)
            {
                return;
            }

            _colorizer.SetNames(names);
            RefreshTheme();
        }
        catch (OperationCanceledException)
        {
            // Typing and detaching invalidate work already in flight.
        }
        catch (Exception exception)
        {
            // Lexical colors remain usable if the workspace is reloading or disposed.
            System.Diagnostics.Trace.TraceWarning("Visual Basic name classification failed: {0}", exception.Message);
        }
    }

    private void InvalidateRequest()
    {
        ++_generation;
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        _colorizer.SetNames([]);
        RefreshTheme();
    }

    internal void RefreshTheme() => _editor.TextArea.TextView.Redraw();

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _attached = false;
        InvalidateRequest();
        _editor.AttachedToVisualTree -= OnAttached;
        _editor.DetachedFromVisualTree -= OnDetached;
        _editor.TextChanged -= OnTextChanged;
        _editor.TextArea.TextView.LineTransformers.Remove(_colorizer);
    }
}
