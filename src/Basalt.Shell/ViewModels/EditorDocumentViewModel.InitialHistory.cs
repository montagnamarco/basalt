namespace Basalt.Shell.ViewModels;

public sealed partial class EditorDocumentViewModel
{
    // Saving can finish off the UI thread; the seed and saved baseline must change together.
    private readonly Lock _initialHistoryGate = new();
    private InitialHistory? _initialHistory;

    private sealed record InitialHistory(string Path, string Original, string Updated, bool Applied, bool Confirmed);

    internal void StageInitialHistory(string original, string updated)
    {
        lock (_initialHistoryGate)
        {
            _initialHistory = new InitialHistory(FilePath, original, updated, false, false);
        }
    }

    private void ObserveInitialHistoryText(string value)
    {
        lock (_initialHistoryGate)
        {
            if (_initialHistory is not { } history) return;

            _initialHistory = !history.Applied && value == history.Updated
                ? history with { Applied = true }
                : null;
        }
    }

    internal void ConfirmInitialHistory()
    {
        lock (_initialHistoryGate)
        {
            if (_initialHistory is { Applied: true } history)
                _initialHistory = history with { Confirmed = true };
        }
    }

    internal (string Original, string Updated)? TakeInitialHistory()
    {
        lock (_initialHistoryGate)
        {
            var history = _initialHistory;
            _initialHistory = null;
            // A view created before confirmation cannot acquire history for an action that may fail.
            if (history is null || !history.Confirmed || FilePath != history.Path
                || Text != history.Updated || OriginalText != history.Original) return null;

            return (history.Original, history.Updated);
        }
    }

    internal void InvalidateInitialHistory()
    {
        lock (_initialHistoryGate)
        {
            _initialHistory = null;
        }
    }

    private void SetSavedBaseline(string text)
    {
        lock (_initialHistoryGate)
        {
            _initialHistory = null;
            OriginalText = text;
            HasDiskBaseline = true;
        }
    }
}
