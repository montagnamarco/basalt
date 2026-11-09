using CommunityToolkit.Mvvm.ComponentModel;
using Basalt.Core.Model;
using Basalt.Core.Localization;

namespace Basalt.Shell.ViewModels;

/// <summary>A document open in an editor tab.</summary>
public sealed partial class EditorDocumentViewModel : ObservableObject
{
    [ObservableProperty] private string _text;
    [ObservableProperty] private bool _isModified;
    [ObservableProperty] private int _caretOffset;

    public EditorDocumentViewModel(string filePath, string text, bool openInDesigner = false, bool isReadOnly = false)
    {
        FilePath = filePath;
        _text = text;
        OriginalText = text;
        OpenInDesigner = openInDesigner;
        IsReadOnly = isReadOnly;
    }

    public string FilePath { get; private set; }
    public string FileName => Path.GetFileName(FilePath);
    public SourceLanguage Language => SourceLanguageExtensions.FromPath(FilePath);

    /// <summary>Generated reference declarations can be read and copied, but never edited or saved.</summary>
    public bool IsReadOnly { get; }

    /// <summary>
    /// Follows a rename or move made in Solution Explorer: the tab keeps its
    /// unsaved text and modified state, only the path (and so file name and
    /// language, for an extension change) moves with it.
    /// </summary>
    internal void Retarget(string newFilePath)
    {
        InvalidateInitialHistory();
        FilePath = newFilePath;
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(Title));
    }

    /// <summary>The document is open in the visual designer rather than the text editor.</summary>
    public bool OpenInDesigner { get; }

    /// <summary>Requests navigation and focus, including when the caret is already at this position.</summary>
    internal void RequestCaret(int offset)
    {
        if (CaretOffset == offset)
        {
            OnPropertyChanged(nameof(CaretOffset));
        }
        else
        {
            CaretOffset = offset;
        }
    }

    private string OriginalText { get; set; }

    /// <summary>
    /// Records that the text on disk now matches this document.
    ///
    /// Updates the dirty-state baseline after the current text has been saved.
    /// </summary>
    public void MarkSaved()
    {
        SetSavedBaseline(Text);
        IsModified = false;
    }

    /// <summary>Tab title, with a marker when there are unsaved changes.</summary>
    public string Title
    {
        get
        {
            var name = FileName;
            if (OpenInDesigner && name.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^".Designer.vb".Length] + ".vb "
                    + Localizer.Get(StringKeys.WinFormsDesignerDesignTabSuffix);
            }

            return IsModified ? $"{name} •" : name;
        }
    }

    /// <summary>Tab symbol: distinguishes designer, VB and C#.</summary>
    public string Icon => OpenInDesigner
        ? "\U0001F3A8"
        : Language switch
        {
            SourceLanguage.VisualBasic => "VB",
            _ => "\U0001F4C4"
        };

    partial void OnTextChanged(string value)
    {
        ObserveInitialHistoryText(value);
        if (IsReadOnly && value != OriginalText)
        {
            Text = OriginalText;
            return;
        }

        IsModified = !string.Equals(value, OriginalText, StringComparison.Ordinal);
        OnPropertyChanged(nameof(Title));
    }

    partial void OnIsModifiedChanged(bool value) => OnPropertyChanged(nameof(Title));

    /// <summary>How many times a save waits out a file another program has open.</summary>
    private const int SaveAttempts = 10;

    /// <summary>
    /// Raised once the file is written, by whichever path saved it: Save, Save All, a designer
    /// writing a form's code, or a run that saves first. Possibly off the interface thread.
    /// </summary>
    public event EventHandler? Saved;

    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (IsReadOnly) return;

        var text = Text;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await File.WriteAllTextAsync(FilePath, text, ct).ConfigureAwait(false);
                break;
            }
            catch (IOException ex) when (attempt < SaveAttempts && IsHeldByAnotherProgram(ex))
            {
                // An antivirus or indexer opening a file just written holds it
                // for a moment; seen as a failed save in the test suite. Visual
                // Studio waits it out too. About a second in all, then the
                // error reaches the user as before.
                await Task.Delay(20 * attempt, ct).ConfigureAwait(false);
            }
        }

        SetSavedBaseline(text);
        IsModified = !string.Equals(Text, text, StringComparison.Ordinal);
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A sharing or lock violation: the file is open elsewhere, not missing or read-only.</summary>
    private static bool IsHeldByAnotherProgram(IOException ex) =>
        (ex.HResult & 0xFFFF) is 32 or 33;
}
