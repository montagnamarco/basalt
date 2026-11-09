using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Basalt.Core.Services;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;

namespace Basalt.Shell;

/// <summary>
/// Where a breakpoint's condition is set.
///
/// Two ways to narrow when a breakpoint stops: an expression that must hold,
/// and a number of passes to wait for. Both are what the debugger evaluates,
/// so what is typed here is what it sees.
/// </summary>
public sealed class BreakpointConditionDialog : Window
{
    private readonly TextBox _condition;
    private readonly TextBox _hitCount;
    private readonly TextBlock _preview;
    private readonly TextBlock _validation;
    private CancellationTokenSource? _previewCancellation;
    private Task _previewRefresh = Task.CompletedTask;
    private string? _lastPreviewCondition;
    private int _previewGeneration;
    private bool _closed;

    /// <summary>The breakpoint as the user left it, or null if they cancelled.</summary>
    public Breakpoint? Result { get; private set; }

    public BreakpointConditionDialog() : this(new Breakpoint("", 1)) { }

    public BreakpointConditionDialog(Breakpoint breakpoint)
    {
        _filePath = breakpoint.FilePath;

        Title = Localizer.Get(StringKeys.BreakpointConditionTitle, Path.GetFileName(breakpoint.FilePath), breakpoint.Line);
        Width = 480;
        SizeToContent = SizeToContent.Height;

        // A floor, so resizing cannot hide what matters.
        MinWidth = 380; MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;

        _condition = new TextBox
        {
            Text = breakpoint.Condition ?? "",
            PlaceholderText = Localizer.Get(StringKeys.BreakpointConditionExample)
        };

        _preview = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.7,
            FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
            TextWrapping = TextWrapping.Wrap
        };

        _condition.TextChanged += (_, _) => QueuePreview();

        _hitCount = new TextBox
        {
            Text = breakpoint.HitCount?.ToString() ?? "",
            PlaceholderText = Localizer.Get(StringKeys.BreakpointConditionEveryTime)
        };
        _validation = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        _validation.Themed(TextBlock.ForegroundProperty, "ErrorForegroundBrush");
        _hitCount.TextChanged += (_, _) => ClearHitCountValidation();

        QueuePreview();

        var ok = new Button { Content = Localizer.Get(StringKeys.ButtonOk), IsDefault = true };
        ok.Click += (_, _) => Accept(breakpoint);

        var cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };
        cancel.Click += (_, _) => Close();

        // Windows order: the primary action (OK) leads, Cancel follows.
        var buttons = DialogButtons.Row(ok, cancel);

        var layout = new StackPanel { Spacing = 12, Margin = new Thickness(20) };

        layout.Children.Add(Labelled(
            Localizer.Get(StringKeys.BreakpointConditionStopWhenTrue),
            _condition,
            Localizer.Get(StringKeys.BreakpointConditionStopWhenTrueHelp)));

        layout.Children.Add(_preview);

        layout.Children.Add(Labelled(
            Localizer.Get(StringKeys.BreakpointConditionHitCount),
            _hitCount,
            Localizer.Get(StringKeys.BreakpointConditionHitCountHelp)));

        layout.Children.Add(_validation);

        layout.Children.Add(buttons);

        Content = layout;

        // Focused when the dialog opens, so it can be used without
        // reaching for the mouse first.
        Opened += (_, _) => _condition.Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            _previewGeneration++;
            _previewCancellation?.Cancel();
        };
    }

    /// <summary>The file this breakpoint is in, which decides the translation.</summary>
    private readonly string _filePath;

    internal string ConditionText
    {
        get => _condition.Text ?? "";
        set
        {
            _condition.Text = value;

            // TextChanged does not fire for a programmatic change, so the
            // preview would otherwise show the previous condition.
            QueuePreview();
        }
    }

    internal string HitCountText
    {
        get => _hitCount.Text ?? "";
        set
        {
            _hitCount.Text = value;
            ClearHitCountValidation();
        }
    }

    internal string PreviewText => _preview.Text ?? "";

    internal Task PreviewRefreshForTests => _previewRefresh;

    internal Func<string, Task>? PreviewTranslatedForTests { get; set; }

    private void QueuePreview()
    {
        if (_closed)
            return;

        var condition = (_condition.Text ?? "").Trim();
        if (string.Equals(condition, _lastPreviewCondition, StringComparison.Ordinal))
            return;

        _lastPreviewCondition = condition;
        var generation = ++_previewGeneration;
        _previewCancellation?.Cancel();
        _previewCancellation = null;
        _preview.Text = "";

        if (condition.Length == 0 || !IsBasic(_filePath))
        {
            _previewRefresh = Task.CompletedTask;
            return;
        }

        var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        _previewRefresh = TranslatePreviewAsync(condition, generation, cancellation);
    }

    private async Task TranslatePreviewAsync(string condition, int generation, CancellationTokenSource cancellation)
    {
        try
        {
            var translated = await Task.Run(
                () => Basalt.Workspace.Debugging.VbConditionTranslator.ToEvaluatorSyntax(condition),
                cancellation.Token).ConfigureAwait(false);

            if (PreviewTranslatedForTests is { } afterTranslation)
                await afterTranslation(translated).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!PreviewIsCurrent(generation, cancellation))
                    return;

                _preview.Text = translated == condition
                    ? ""
                    : Localizer.Get(StringKeys.BreakpointConditionEvaluates, translated);
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (PreviewIsCurrent(generation, cancellation))
                    _preview.Text = Localizer.Get(StringKeys.BreakpointConditionPreviewFailed);
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_previewCancellation, cancellation))
                    _previewCancellation = null;
            });
            cancellation.Dispose();
        }
    }

    private bool PreviewIsCurrent(int generation, CancellationTokenSource cancellation) =>
        !_closed && generation == _previewGeneration && !cancellation.IsCancellationRequested;

    private static bool IsBasic(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() is ".vb" or ".vbhtml" or ".vbrazor" or ".bas";

    internal void Accept(Breakpoint breakpoint)
    {
        var condition = (_condition.Text ?? "").Trim();

        if (!TryReadHitCount(out var hits))
        {
            var message = Localizer.Get(StringKeys.BreakpointHitCountInvalid);
            _validation.Text = message;
            _validation.IsVisible = true;
            DataValidationErrors.SetErrors(_hitCount, [message]);
            _hitCount.Focus();
            return;
        }

        Result = breakpoint with
        {
            Condition = condition.Length == 0 ? null : condition,
            HitCount = hits
        };

        Close();
    }

    private void ClearHitCountValidation()
    {
        // TextChanged can still be queued when Accept reports the error.
        // Clear it only when the current value is valid, not on a delayed notification.
        if (!TryReadHitCount(out _)) return;

        _validation.IsVisible = false;
        DataValidationErrors.SetErrors(_hitCount, []);
    }

    private bool TryReadHitCount(out int? hits)
    {
        hits = null;
        var text = (_hitCount.Text ?? "").Trim();
        if (text.Length == 0) return true;
        if (!int.TryParse(text, out var parsed) || parsed <= 0) return false;

        hits = parsed;
        return true;
    }

    private static Control Labelled(string label, Control editor, string hint)
    {
        var panel = new StackPanel { Spacing = 4 };

        panel.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        panel.Children.Add(editor);
        panel.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        });

        return panel;
    }
}
