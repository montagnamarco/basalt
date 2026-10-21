using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using System.ComponentModel;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Editing;
using Basalt.Core.Model;
using Basalt.Core.Settings;
using Basalt.Shell.Syntax;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Completion;

namespace Basalt.Shell.Controls;

/// <summary>
/// Text editor with syntax highlighting and completion provided by Roslyn,
/// working for both C# and VB.NET.
/// </summary>
public sealed partial class CodeEditor : UserControl
{
    private readonly TextEditor _editor;
    private readonly EditorDocumentViewModel _document;
    private readonly MainWindowViewModel _shell;
    private readonly VisualBasicSnippetInput _snippets;
    private CompletionWindow? _completionWindow;

    /// <summary>Every candidate of the open list, before it was narrowed to what is typed.</summary>
    private IReadOnlyList<CompletionItem>? _completionCandidates;

    /// <summary>
    /// Whether the user moved the highlight of the open list with the arrow
    /// keys. Only such a choice may be taken by Enter, Tab or a space when
    /// nothing is typed, and it survives a refresh of the list while it is shown.
    /// </summary>
    private bool _completionHighlightMoved;
    private bool _completionSuggestionMode;
    private readonly EditorRequestGate _completionRequests = new();
    private readonly EditorRequestGate _signatureRequests = new();

    /// <summary>
    /// Whether the completion list opens on its own while typing.
    ///
    /// On by default, as in Visual Studio: waiting for a dot means the list
    /// never appears for a bare name, which is most of what anyone types.
    /// </summary>
    private bool _suggestAutomatically = true;
    private CancellationTokenSource? _diagnosticsDebounce;

    /// <summary>Set while the editor rewrites its own text, to avoid re-entrancy.</summary>
    private bool _suppressTextChanged;

    /// <summary>Draws the wavy underlines under errors and warnings.</summary>
    private readonly DiagnosticSquiggles _squiggles;

    /// <summary>Grammar-based colouring, for the languages Roslyn does not cover.</summary>
    private TextMateHighlighting? _textMate;

    public CodeEditor(EditorDocumentViewModel document, MainWindowViewModel shell)
    {
        _document = document;
        _shell = shell;

        _editor = new TextEditor
        {
            Document = new TextDocument(document.Text),
            FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
            FontSize = 13,
            ShowLineNumbers = true,
            Options = { ConvertTabsToSpaces = true, IndentationSize = 4 }
        };

        _snippets = new VisualBasicSnippetInput(_editor, ApplyTypingEdit);

        ApplySyntaxHighlighting();

        InstallFolding();

        // The document can change under the editor: a refactoring rewrites the
        // file and tells the document, and until this existed the editor went
        // on showing the old text. The change was on disk, invisible until the
        // file was closed and reopened.
        _document.PropertyChanged += OnDocumentPropertyChanged;

        _squiggles = new DiagnosticSquiggles(_editor.Document);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_squiggles);

        InstallInlineSuggestions();

        // Left of the line numbers, so a click to set a breakpoint cannot be
        // mistaken for a click to select a line.
        BreakpointMargin = new BreakpointMargin();
        _editor.TextArea.LeftMargins.Insert(0, BreakpointMargin);

        // Between the breakpoints and the line numbers, as in Visual Studio.
        GitChangeMargin = new GitChangeMargin();
        _editor.TextArea.LeftMargins.Insert(1, GitChangeMargin);

        EditorMenu = new EditorContextMenu(_editor);

        _editor.TextChanged += OnTextChanged;
        _editor.TextArea.TextEntered += OnTextEntered;

        InstallHover();

        // Leaving a line finishes it, however the user leaves: arrow keys, a
        // click elsewhere, or moving focus out of the editor entirely.
        _editor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
        _editor.TextArea.LostFocus += OnEditorLostFocus;
        // Tunnelling: AvaloniaEdit's own Enter handling runs on the bubbling
        // pass, so a bubbling handler here would fire after the newline was
        // already inserted and could no longer replace it.
        _editor.TextArea.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // Run before the text area's native snippet handler wraps the last field.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (_completionWindow is null && _snippets.HandleFieldKey(e)) e.Handled = true;
        }, RoutingStrategies.Tunnel);

        // Deleting a letter of the name widens what matches. The text area removes
        // the letter while the key is handled, and the bubbling pass comes after
        // that, so the list is narrowed at once over the text as it now is. The
        // text area marks the key handled, hence the handled events too.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Back or Key.Delete && _completionWindow is not null)
                RefreshCompletionList();
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        // Brackets are handled before the character is inserted, so the pair
        // can be written as a single edit the user undoes in one step.
        _editor.TextArea.AddHandler(TextInputEvent, OnTextInputForBrackets, RoutingStrategies.Tunnel);

        InstallSmartTags();
        Content = EditorFindBar.Wrap(_editor, CreateNavigationLayout());

        // Roslyn's first formatting call costs a few hundred milliseconds while
        // it builds its caches. Paying that here keeps the first Enter as quick
        // as every later one.
        if (_document.Language is SourceLanguage.VisualBasic)
            _ = WarmUpFormattingAsync();
    }

    /// <summary>Primes the formatter so the first keystroke is not the slow one.</summary>
    private async Task WarmUpFormattingAsync()
    {
        try
        {
            await _shell
                .ApplyTypingConventionsAsync(_editor.Text, _document.Language, 0)
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Warm-up is best effort: a failure here must not affect editing.
        }
    }

    /// <summary>
    /// Applies a syntax definition, chosen from the file extension.
    ///
    /// The language alone is not enough: a project holds views, stylesheets and
    /// configuration besides its source files, and those would otherwise open
    /// as plain text.
    /// </summary>
    /// <summary>
    /// Which theme "follow the system" came out as.
    ///
    /// Read from the variant Avalonia settled on rather than guessed: it is
    /// the only thing that knows what the desktop asked for.
    /// </summary>
    private AppTheme SystemTheme() =>
        ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
            ? AppTheme.Dark
            : AppTheme.Light;

    /// <summary>
    /// Colours the document.
    ///
    /// TextMate first, where a grammar exists: for Razor especially it is not
    /// a small improvement, since HTML highlighting reads the embedded code
    /// blocks as plain markup. AvaloniaEdit's own definitions cover the rest.
    /// </summary>
    private void ApplySyntaxHighlighting()
    {
        _textMate = TextMateHighlighting.InstallFor(_editor, _document.FilePath, _theme);

        if (_textMate is not null) return;

        var name = Path.GetExtension(_document.FilePath).ToLowerInvariant() switch
        {
            ".cs" => "C#",
            ".vb" => "VB",

            // Razor views are markup with embedded code; HTML highlighting
            // renders the bulk of them correctly.
            ".cshtml" or ".vbhtml" or ".razor" or ".html" or ".htm" => "HTML",

            ".axaml" or ".xaml" or ".csproj" or ".vbproj"
                or ".xml" or ".props" or ".targets" or ".config" => "XML",

            ".json" => "Json",
            ".css" or ".scss" => "CSS",
            ".js" => "JavaScript",
            ".md" => "MarkDown",
            _ => null
        };

        // A language the extension list above does not name colours itself:
        // its provider declares the built-in definition it wants.
        name ??= _shell.Languages.ForFile(_document.FilePath)?.Highlighting?.BuiltInDefinitionName;

        if (name is null) return;

        // VB is the one built-in whose colours must follow the theme: its
        // stock definition is fixed for a white page. See VisualBasicHighlighting.
        _editor.SyntaxHighlighting = name == "VB"
            ? VisualBasicHighlighting.For(IdeThemes.IsDark(_theme))
            : AvaloniaEdit.Highlighting.HighlightingManager.Instance.GetDefinition(name);
    }

    /// <summary>
    /// Takes the document's text when something other than typing changed it.
    /// </summary>
    private FoldingManager? _folding;

    /// <summary>The text on screen, for the tests.</summary>
    internal string TextForTests => _editor.Text;

    /// <summary>The document behind the editor, for the tests.</summary>
    internal AvaloniaEdit.Document.TextDocument DocumentForTests => _editor.Document;

    /// <summary>Whether the completion list is showing, for the tests.</summary>
    internal bool CompletionOpenForTests => _completionWindow is not null;

    /// <summary>The open completion popup itself, for tests that check where it lands.</summary>
    internal CompletionWindow? CompletionWindowForTests => _completionWindow;

    /// <summary>How many times completion was asked for, for the tests.</summary>
    internal int CompletionRequestsForTests { get; private set; }

    /// <summary>How many entries the last request produced, for the tests.</summary>
    internal int LastCompletionCountForTests { get; private set; } = -1;

    internal int LastCompletionOffered => LastCompletionCountForTests;



    /// <summary>Types text as a person would, for the tests.</summary>
    /// <summary>Selects a run of text, for the tests.</summary>
    internal void SelectForTests(int start, int length) =>
        _editor.Select(start, length);

    /// <summary>Deletes what is selected, for the tests.</summary>
    internal void DeleteSelectionForTests() => _editor.TextArea.Selection.ReplaceSelectionWithText("");

    internal void TypeForTests(string text)
    {
        foreach (var character in text)
        {
            // Only the event: the text area inserts the character itself when
            // it handles it. Inserting here as well typed everything twice —
            // "Console.." — and then completion had nothing to offer, which
            // looked like the completion being broken.
            _editor.TextArea.RaiseEvent(new Avalonia.Input.TextInputEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.TextInputEvent,
                Text = character.ToString()
            });
        }
    }

    /// <summary>The fold marks, for the tests.</summary>
    internal FoldingManager? FoldingForTests => _folding;

    /// <summary>Where the caret is, for the tests.</summary>
    internal int CaretOffsetForTests
    {
        get => _editor.CaretOffset;
        set => _editor.CaretOffset = value;
    }
    private CancellationTokenSource? _foldingDebounce;

    /// <summary>
    /// Turns folding on for a Visual Basic file.
    ///
    /// Only for Visual Basic: the strategy reads VB keywords, and offering
    /// arrows that fold nothing on a .json would be worse than none.
    /// </summary>
    private void InstallFolding()
    {
        if (_document.Language != SourceLanguage.VisualBasic) return;

        _folding = FoldingManager.Install(_editor.TextArea);

        RefreshFolding();
    }

    /// <summary>Puts the fold marks back in step with the text.</summary>
    internal void RefreshFolding()
    {
        if (_folding is null) return;

        VbFoldingStrategy.Update(_folding, _editor.Document);
    }

    /// <summary>Closes every block.</summary>
    internal void FoldAll() => SetAllFolded(true);

    /// <summary>Opens every block.</summary>
    internal void UnfoldAll() => SetAllFolded(false);

    private void SetAllFolded(bool folded)
    {
        if (_folding is null) return;

        // Walked by offset: the manager offers no list of everything it holds.
        var at = 0;

        while (_folding.GetNextFolding(at) is { } section)
        {
            section.IsFolded = folded;
            at = section.StartOffset + 1;
        }
    }

    /// <summary>Folds or unfolds the block the caret is in.</summary>
    internal void ToggleFoldAtCaret()
    {
        if (_folding is null) return;

        // The innermost one: the caret is usually inside several.
        var section = _folding.GetFoldingsContaining(_editor.CaretOffset)
            .OrderByDescending(f => f.StartOffset)
            .FirstOrDefault();

        if (section is null) return;

        section.IsFolded = !section.IsFolded;
    }

    private void OnDocumentPropertyChanged(
        object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EditorDocumentViewModel.Text)) return;

        // The editor is what changed the document a moment ago: taking the
        // text back would be a loop, and would move the caret on every
        // keystroke.
        if (string.Equals(_document.Text, _editor.Text, StringComparison.Ordinal)) return;

        var caret = _editor.CaretOffset;

        // The first line on screen, so the view does not jump to the top.
        var firstVisible = _editor.TextArea.TextView.ScrollOffset.Y / _editor.TextArea.TextView.DefaultLineHeight;

        _suppressTextChanged = true;

        try
        {
            // Through the document rather than TextEditor.Text, so the undo
            // stack keeps the change and it can be undone like any other.
            _editor.Document.Replace(0, _editor.Document.TextLength, _document.Text);
        }
        finally
        {
            _suppressTextChanged = false;
        }

        // Where the reader was, as near as the new text allows: a refactoring
        // that sent the caret to the top would lose their place every time.
        _editor.CaretOffset = Math.Clamp(caret, 0, _editor.Document.TextLength);

        var line = (int)Math.Clamp(firstVisible + 1, 1, _editor.Document.LineCount);

        _editor.ScrollToLine(line);

        ShowDiagnostics();
    }

    private void OnTextChanged(object? sender, EventArgs e)
    {
        if (_suppressTextChanged) return;

        _document.Text = _editor.Text;

        // Diagnostics are recomputed once typing pauses: doing it on every
        // keystroke would make the editor stutter on large files.
        _diagnosticsDebounce?.Cancel();
        _diagnosticsDebounce = new CancellationTokenSource();
        _ = RefreshDiagnosticsAfterPauseAsync(_diagnosticsDebounce.Token);

        // The fold marks too: reading the whole file on every keystroke would
        // make a large one stutter.
        _foldingDebounce?.Cancel();
        _foldingDebounce = new CancellationTokenSource();
        _ = RefreshFoldingAfterPauseAsync(_foldingDebounce.Token);
    }

    private async Task RefreshDiagnosticsAfterPauseAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(true);
            await _shell.RefreshDiagnosticsAsync(_document).ConfigureAwait(true);
            ShowDiagnostics();
        }
        catch (OperationCanceledException)
        {
            // The user kept typing: the next computation takes precedence.
        }
    }

    /// <summary>Line the caret was on last, used to detect leaving it.</summary>
    private int _lastCaretLine = -1;

    /// <summary>
    /// Formats the line the caret has just left.
    ///
    /// Visual Basic tidies a line when you leave it, not only when you press
    /// Enter: arrow keys and mouse clicks finish a line just as much.
    /// </summary>
    private async void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        _snippets.CancelPending();
        // Raised even while the editor is rewriting itself: the status bar
        // should follow the caret wherever it has been put.
        CaretMoved?.Invoke(this, EventArgs.Empty);

        if (_suppressTextChanged) return;

        var caret = Math.Clamp(_editor.CaretOffset, 0, _editor.Document.TextLength);
        var line = _editor.Document.GetLineByOffset(caret).LineNumber;

        var previous = _lastCaretLine;
        _lastCaretLine = line;

        // Still on the same line, or this is the first position we have seen.
        if (previous < 0 || previous == line) return;

        await FormatLineOnLeavingAsync(previous);
    }

    private async void OnEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        _snippets.CancelPending();
        if (_lastCaretLine < 0) return;

        await FormatLineOnLeavingAsync(_lastCaretLine);
    }

    /// <summary>Exposed for tests: headless input never reaches the text area.</summary>
    internal Task FormatLineOnLeavingForTestsAsync(int lineNumber) =>
        FormatLineOnLeavingAsync(lineNumber);

    /// <summary>
    /// Applies the language's conventions to a line the caret is no longer on.
    ///
    /// The caret is preserved exactly: the user has already moved on, and
    /// nudging them back would be worse than leaving the line untidy.
    /// </summary>
    private async Task FormatLineOnLeavingAsync(int lineNumber)
    {
        if (_snippets.IsActive) return;
        if (!AutoFormatWhileTyping) return;
        if (_document.Language is not SourceLanguage.VisualBasic) return;
        if (lineNumber < 1 || lineNumber > _editor.Document.LineCount) return;

        var line = _editor.Document.GetLineByNumber(lineNumber);
        var content = _editor.Document.GetText(line.Offset, line.Length);
        if (content.Trim().Length == 0) return;

        var snapshot = _editor.Text;

        var result = _document.Language == SourceLanguage.VisualBasic
            ? await _shell
                .CompleteLineAsync(snapshot, _document.Language, line.EndOffset)
                .ConfigureAwait(true)
            : await _shell
                .FormatLineAsync(snapshot, _document.Language, line.EndOffset)
                .ConfigureAwait(true);

        // Identifier casing needs the project's symbols, so it comes from the
        // language service rather than the standalone formatter.
        var corrected = _document.Language == SourceLanguage.VisualBasic
            ? await _shell
                .CorrectIdentifierCasingAsync(_document.FilePath, result.Text, lineNumber - 1)
                .ConfigureAwait(true)
            : result.Text;

        var changed = result.Changed
                      || !string.Equals(corrected, snapshot, StringComparison.Ordinal);

        if (!changed) return;

        // The user kept typing while this ran: their text wins.
        if (!string.Equals(snapshot, _editor.Text, StringComparison.Ordinal)) return;

        _suppressTextChanged = true;
        try
        {
            EditorTypingChanges.Apply(_editor, snapshot, corrected);
        }
        finally
        {
            _suppressTextChanged = false;
        }

        _document.Text = _editor.Text;
    }

    /// <summary>Puts the fold marks back in step once typing stops.</summary>
    private async Task RefreshFoldingAfterPauseAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(400, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        RefreshFolding();
    }

    /// <summary>Hands the current file's diagnostics to the underline renderer.</summary>
    internal void ShowDiagnostics()
    {
        var mine = _shell.Diagnostics
            .Where(d => string.Equals(d.FilePath, _document.FilePath, StringComparison.Ordinal))
            .ToList();

        _squiggles.SetDiagnostics(mine);
        _editor.TextArea.TextView.InvalidateLayer(_squiggles.Layer);
    }

    /// <summary>
    /// Closes a bracket or quote as it is opened, and steps over a closing one.
    ///
    /// Runs before the character is inserted so that the pair is one edit:
    /// pressing undo once should remove both, not leave the closing half
    /// behind.
    /// </summary>
    private void OnTextInputForBrackets(object? sender, TextInputEventArgs e)
    {
        if (_document.Language == SourceLanguage.VisualBasic)
            VisualBasicCompletionInput.HandleText(_completionWindow, e, _completionSuggestionMode, _completionHighlightMoved);

        if (!AutoCloseBrackets) return;
        if (e.Text is not { Length: 1 } input) return;

        // With a selection the character replaces it, which is a different
        // operation from completing a pair.
        if (!_editor.TextArea.Selection.IsEmpty) return;

        var action = BracketCompletion.ForTypedCharacter(
            _editor.Text, _editor.CaretOffset, input[0]);

        if (action.IsNone) return;

        if (action.SkipLength > 0)
        {
            _editor.CaretOffset += action.SkipLength;
            e.Handled = true;
            SuggestionTyped();
            return;
        }

        _editor.Document.Insert(_editor.CaretOffset, input + action.Insert);

        // Document.Insert leaves the caret after everything written; the pair
        // is meant to be typed into, so the caret steps back inside it.
        _editor.CaretOffset += action.CaretOffset;

        e.Handled = true;
        OnTextEntered(sender, e);
    }

    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;

        SuggestionTyped();

        // A name going on while the list is open narrows it at once, over every
        // candidate: the text is in the document by now, as the list is asked.
        // Whatever is typed, the refresh decides whether the list still belongs
        // to the word being written: a space or a colon ends it.
        if (_completionWindow is not null)
            RefreshCompletionList();

        // Guarded, and no longer "async void": anything thrown while working
        // out what to offer used to reach the runtime, where it either took
        // the application down or — worse for finding it — was swallowed and
        // the list simply never appeared.
        Guarded.Run(() => OnTextEnteredAsync(e.Text), _shell.WriteOutput, "editor");
    }

    /// <summary>What to offer after a character was typed.</summary>
    /// <param name="typed">
    /// The text, taken by value rather than read off the event.
    /// </param>
    /// <remarks>
    /// The caller checks that the event carries something, but the check does
    /// not survive the await: the arguments are mutable and this runs later,
    /// so the compiler was right to warn that e.Text[0] could be indexing
    /// nothing. A dead key or an input method sends a text event with no text.
    /// </remarks>
    private async Task OnTextEnteredAsync(string typed)
    {
        if (typed.Length == 0) return;

        if (typed == "'" && AutoFormatWhileTyping && _document.Language == SourceLanguage.VisualBasic &&
            await VisualBasicDocumentationInput.TryGenerateAsync(_editor)) return;

        // The dot is the natural trigger in both languages, and it is worth
        // answering at once: the member list is what the dot was typed for.
        if (typed == ".")
        {
            await ShowCompletionAsync();
            return;
        }

        // A space after As, New, Of, Implements and the like opens the list, as
        // it does in Visual Studio: Roslyn decides where, and the providers
        // decide whether there is anything to offer (inside a string there
        // is not, and nothing opens).
        if (typed == " "
            && _completionWindow is null
            && _suggestAutomatically
            && _document.Language == SourceLanguage.VisualBasic
            && await _shell.ShouldTriggerCompletionAsync(_document.FilePath, _editor.CaretOffset, _editor.Text, ' '))
        {
            await ShowCompletionAsync(trigger: ' ');
            return;
        }

        // A letter opens the list as well, the way Visual Studio does: waiting
        // for a dot means the list never appears for a bare name, which is
        // most of what anyone types. Only on the first letters of a word — in
        // the middle of one the list is already open and filtering itself.
        if (_completionWindow is null
            && _suggestAutomatically
            && char.IsLetter(typed[0])
            && WordBeforeCaret().Length >= 1)
        {
            // After a pause, not on the keystroke: seven letters used to mean
            // seven round trips through Roslyn, five of them still in flight
            // when the next one started.
            RequestCompletionAfterPause();
            return;
        }

        // The parameters of the call being written.
        if (typed is "(" or ",")
        {
            await ShowSignatureHelpAsync();
            return;
        }

        // A closing brace lands unindented as it is typed; re-indenting it here
        // is what makes it snap back to its block level.
        if (_shell.TriggersFormatting(typed[0], _document.Language))
            await FormatCurrentLineAsync();

        // Visual Basic is deliberately not formatted per keystroke. Formatting
        // is asynchronous while typing is not, so a result computed from an
        // older document would land after further characters had arrived and
        // overwrite them. The line is formatted on Enter instead, once the user
        // has finished writing it.
    }

    /// <summary>
    /// Applies Visual Basic conventions to the line the caret is on: keyword
    /// casing, spacing around operators, and indentation.
    ///
    /// The whole line is corrected rather than the last word alone, because in
    /// "end if" the word "end" was finished earlier and would otherwise keep
    /// its lowercase spelling.
    /// </summary>
    internal async Task ApplyVisualBasicConventionsAsync()
    {
        if (!AutoFormatWhileTyping) return;
        if (_document.Language != SourceLanguage.VisualBasic) return;

        var caret = _editor.CaretOffset;

        // The document as it stands now. Formatting runs asynchronously, and
        // the user keeps typing meanwhile: applying a result computed from an
        // older document would overwrite the characters typed since.
        var snapshot = _editor.Text;

        var result = await _shell
            .ApplyTypingConventionsAsync(snapshot, _document.Language, caret)
            .ConfigureAwait(true);

        if (!string.Equals(snapshot, _editor.Text, StringComparison.Ordinal)) return;

        // Identifier casing needs the project's symbols, so it runs against the
        // language service rather than the standalone formatter.
        var lineIndex = _editor.Document.GetLineByOffset(
            Math.Clamp(caret, 0, result.Text.Length)).LineNumber - 1;

        var withIdentifiers = await _shell
            .CorrectIdentifierCasingAsync(_document.FilePath, result.Text, lineIndex)
            .ConfigureAwait(true);

        if (!string.Equals(snapshot, _editor.Text, StringComparison.Ordinal)) return;

        if (string.Equals(withIdentifiers, _editor.Text, StringComparison.Ordinal)) return;

        // The declaration and its associated terminator can both change.
        // Preserve a caret that moved while the language service was working.
        _suppressTextChanged = true;
        try
        {
            EditorTypingChanges.Apply(_editor, snapshot, withIdentifiers,
                _editor.CaretOffset == caret ? result.Caret : null);
        }
        finally
        {
            _suppressTextChanged = false;
        }
        _document.Text = _editor.Text;
    }

    /// <summary>
    /// Applies an updated document by rewriting just the line the caret is on.
    ///
    /// The two versions differ only within that line, so a targeted replacement
    /// leaves the rest of the document — and any pending input — untouched.
    /// </summary>
    private void ReplaceCurrentLine(string updatedDocument, int caretAfter)
    {
        var caret = Math.Clamp(_editor.CaretOffset, 0, _editor.Document.TextLength);
        var line = _editor.Document.GetLineByOffset(caret);

        var updated = updatedDocument.Split('\n');
        var index = line.LineNumber - 1;
        if (index < 0 || index >= updated.Length) return;

        var replacement = updated[index];
        var current = _editor.Document.GetText(line.Offset, line.Length);

        if (string.Equals(current, replacement, StringComparison.Ordinal)) return;

        _suppressTextChanged = true;
        try
        {
            _editor.Document.Replace(line.Offset, line.Length, replacement);
            _editor.CaretOffset = Math.Clamp(caretAfter, 0, _editor.Document.TextLength);
        }
        finally
        {
            _suppressTextChanged = false;
        }

        _document.Text = _editor.Text;
    }

    /// <summary>
    /// Handles Enter in Visual Basic: tidy the line being left, insert the new
    /// line at the right indentation, and write the block's closing line when
    /// one has just been opened.
    ///
    /// Done as a single edit so one undo takes the whole thing back, and so the
    /// caret lands where the user expects rather than being nudged by three
    /// separate operations.
    /// </summary>
    /// <summary>Entry point for tests: headless input never reaches the text area.</summary>
    internal Task HandleEnterForTestsAsync() => HandleVisualBasicEnterAsync();

    private async Task HandleVisualBasicEnterAsync()
    {
        if (!AutoFormatWhileTyping)
        {
            InsertPlainNewLine();
            return;
        }

        await VisualBasicEnterInput.HandleAsync(_editor, _shell, _document.FilePath, ApplyTypingEdit);

        // The edits above ran with change handling off: the fresh line is
        // typing all the same.
        SuggestionTyped();
    }

    private void ApplyTypingEdit(Action action)
    {
        _suppressTextChanged = true;
        try { action(); }
        finally { _suppressTextChanged = false; }
        _lastCaretLine = _editor.Document.GetLineByOffset(_editor.CaretOffset).LineNumber;
        _document.Text = _editor.Text;
    }

    /// <summary>Inserts a newline the way the editor would, with no extra work.</summary>
    private void InsertPlainNewLine()
    {
        var caret = _editor.CaretOffset;
        _editor.Document.Insert(caret, "\n");
        _editor.CaretOffset = caret + 1;
    }

    /// <summary>
    /// Indents a line the user has just started with Enter.
    ///
    /// AvaloniaEdit copies the previous line's indentation, which is wrong
    /// after a block opens or closes. The correct column comes from the
    /// language service, and is applied only while the line is still empty so
    /// nothing the user typed is disturbed.
    /// </summary>
    internal async Task IndentNewLineAsync()
    {
        if (!AutoFormatWhileTyping) return;
        if (_document.Language is not SourceLanguage.VisualBasic) return;

        var caret = _editor.CaretOffset;
        var line = _editor.Document.GetLineByOffset(caret);
        var existing = _editor.Document.GetText(line.Offset, line.Length);

        if (existing.Trim().Length > 0) return;

        var wanted = await _shell
            .GetIndentationAsync(_editor.Text, _document.Language, line.Offset)
            .ConfigureAwait(true);

        if (wanted == existing.Length) return;

        _suppressTextChanged = true;
        try
        {
            _editor.Document.Replace(line.Offset, line.Length, new string(' ', wanted));
            _editor.CaretOffset = line.Offset + wanted;
        }
        finally
        {
            _suppressTextChanged = false;
        }

        _document.Text = _editor.Text;
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            _completionDebounce?.Cancel();
            _completionRequests.Invalidate();
            _signatureRequests.Invalidate();
            _signatureWindow?.Close();
        }

        // A suggestion answers to Tab, Ctrl+Right and Esc before anything
        // else does, and only while one is showing.
        if (_inline.TryHandleKey(e)) return;

        // The arrow keys move the highlight of the list: from then on the entry
        // under it is the user's choice, not the one the list picked for itself.
        if (_completionWindow is not null && e.Key is Key.Up or Key.Down)
            _completionHighlightMoved = true;

        if (_document.Language == SourceLanguage.VisualBasic &&
            VisualBasicCompletionInput.HandleKey(_editor, _completionWindow, e, _completionHighlightMoved))
        {
            // Committing a snippet keyword is already the first Tab in Tab, Tab.
            if (e.Key == Key.Tab && _snippets.HandleKey(e) is { } armSnippet)
            {
                CancelPendingCompletion();
                Guarded.Run(() => armSnippet, _shell.WriteOutput, "editor");
            }
            return;
        }

        // The native snippet session owns navigation and finishing its fields.
        if (_snippets.IsActive && e.Key is Key.Tab or Key.Enter or Key.Escape) return;

        // A list opened with nothing selected, after a dot that may end a
        // sentence in a template's markup, is only a suggestion: Enter closes
        // it and starts the new line. Closing alone is not enough: the list's
        // own handler is already on this event's route, and it swallowed Enter.
        // PerformTextInput is what the editor does for Enter, indentation included.
        // Visual Basic files have their own Enter handling above.
        if (_document.Language != SourceLanguage.VisualBasic &&
            e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None &&
            _completionWindow is { CompletionList.SelectedItem: null } unselected)
        {
            unselected.Close();
            _editor.TextArea.PerformTextInput("\n");
            e.Handled = true;
            return;
        }

        if (_document.Language == SourceLanguage.VisualBasic && _snippets.HandleKey(e) is { } snippetTask)
        {
            // The Tab belongs to the snippet now: the list typing its shortcut
            // queued would otherwise open a moment later, over the expansion.
            CancelPendingCompletion();
            e.Handled = true;
            Guarded.Run(() => snippetTask, _shell.WriteOutput, "editor");
            return;
        }

        if (_document.Language == SourceLanguage.VisualBasic && e.Key == Key.Space &&
            e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt))
        {
            _completionSuggestionMode = !_completionSuggestionMode;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            await ShowSignatureHelpAsync();
            return;
        }

        // Both shortcuts invoke the member list at the current position.
        if (e.Key is Key.Space or Key.J && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await ShowCompletionAsync();
            return;
        }

        // Enter is handled here rather than left to the editor: the line being
        // left has to be tidied, a block may need closing, and the new line
        // needs the right indentation — all in one edit the user can undo once.
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (_document.Language == SourceLanguage.VisualBasic)
            {
                e.Handled = true;
                Guarded.Run(HandleVisualBasicEnterAsync, _shell.WriteOutput, "editor");
                return;
            }

            await FormatCurrentLineAsync();

            // The newline arrives only after this handler returns, so indenting
            // the new line is queued rather than done here.
            Dispatcher.UIThread.Post(
                () => _ = IndentNewLineAsync(), DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Re-indents the line holding the caret.
    ///
    /// Text and caret are written back together: changing a line's indentation
    /// shifts every position after it, and setting the text alone would leave
    /// the caret at the wrong column.
    /// </summary>
    /// <summary>
    /// Tidies the selected lines, leaving the rest of the file alone.
    /// </summary>
    internal async Task FormatSelectionAsync()
    {
        if (_editor.SelectionLength <= 0) return;

        var start = _editor.SelectionStart;
        var length = _editor.SelectionLength;
        var caret = _editor.CaretOffset;

        // The formatter answers for the text as it was when asked. Typing while it
        // works makes that answer stale: writing it back would erase the typing.
        var snapshot = _editor.Text;
        var result = await _shell
            .FormatRangeAsync(snapshot, _document.Language, start, length)
            .ConfigureAwait(true);

        if (!result.Changed || !string.Equals(snapshot, _editor.Text, StringComparison.Ordinal)) return;

        _suppressTextChanged = true;

        try
        {
            _editor.Document.Replace(0, _editor.Document.TextLength, result.Text);
        }
        finally
        {
            _suppressTextChanged = false;
        }

        _editor.CaretOffset = Math.Clamp(caret, 0, _editor.Document.TextLength);

        _document.Text = _editor.Text;
    }

    internal async Task FormatCurrentLineAsync()
    {
        if (!AutoFormatWhileTyping) return;
        if (_document.Language is not SourceLanguage.VisualBasic) return;

        var caret = _editor.CaretOffset;

        // As for the selection: the answer applies only to the text it was computed from.
        var snapshot = _editor.Text;
        var line = _editor.Document.GetLineByOffset(caret).LineNumber;
        var result = await _shell
            .FormatLineAsync(snapshot, _document.Language, caret)
            .ConfigureAwait(true);

        // The replacement goes to the caret's line, so the caret must still be on the line formatted.
        if (!result.Changed || !string.Equals(snapshot, _editor.Text, StringComparison.Ordinal) ||
            _editor.Document.GetLineByOffset(_editor.CaretOffset).LineNumber != line) return;

        ReplaceCurrentLine(result.Text, result.Caret);
    }

    /// <summary>Whether lines are re-indented as the user types.</summary>
    /// <summary>
    /// The margin where breakpoints are set.
    ///
    /// Exposed so the window can connect it to the debugging session, which
    /// owns the breakpoints: they must survive this editor being closed.
    /// </summary>
    public BreakpointMargin BreakpointMargin { get; }

    /// <summary>The strip marking lines that differ from the last commit.</summary>
    public GitChangeMargin GitChangeMargin { get; }

    /// <summary>
    /// The menu shown on a right click.
    ///
    /// Exposed so the window can act on what is chosen: the editor knows the
    /// text, the window knows the solution, and only the window can navigate.
    /// </summary>
    public EditorContextMenu EditorMenu { get; }

    /// <summary>The file this editor is showing.</summary>
    public string FilePath => _document.FilePath;

    /// <summary>
    /// Puts the caret in the text.
    ///
    /// The editor is a wrapper: focusing it leaves the text area unfocused,
    /// and keystrokes go nowhere.
    /// </summary>
    public void FocusText() => _editor.TextArea.Focus();

    /// <summary>The document this editor is showing.</summary>
    internal EditorDocumentViewModel Document => _document;

    public bool AutoFormatWhileTyping { get; set; } = true;

    /// <summary>Raised when the caret moves, so the status bar can follow it.</summary>
    public event EventHandler? CaretMoved;

    /// <summary>Whether brackets and quotes close themselves as they are opened.</summary>
    public bool AutoCloseBrackets { get; set; } = true;

    /// <summary>
    /// Applies the user's settings to this editor.
    ///
    /// Called on every change rather than only when a file is opened, so a
    /// setting takes effect where the user can see it.
    /// </summary>
    /// <summary>
    /// The theme the syntax colours follow.
    ///
    /// Kept because highlighting is installed once per document and has to be
    /// told when the theme changes afterwards.
    /// </summary>
    private AppTheme _theme = AppTheme.Light;

    public void ApplySettings(IdeSettings settings)
    {
        var editor = settings.Editor;

        // The setting existed and was shown in the settings window; nothing
        // read it, so turning it off changed nothing.
        _suggestAutomatically = editor.CompleteAutomatically;

        // Syntax colours follow the interface theme: Solarized panels around
        // Dark+ colours read as two themes at once.
        var theme = settings.Appearance.Theme == AppTheme.System
            ? SystemTheme()
            : settings.Appearance.Theme;

        if (theme != _theme)
        {
            _theme = theme;

            // TextMate can be re-themed in place. A built-in definition cannot,
            // so it is chosen again for the new theme.
            if (_textMate is not null) _textMate.SetTheme(theme);
            else ApplySyntaxHighlighting();
        }

        _editor.FontFamily = new FontFamily(editor.FontFamily);
        _editor.FontSize = editor.FontSize;
        _editor.ShowLineNumbers = editor.ShowLineNumbers;
        _editor.WordWrap = editor.WordWrap;

        _editor.Options.ConvertTabsToSpaces = editor.ConvertTabsToSpaces;
        _editor.Options.IndentationSize = editor.IndentationSize;
        _editor.Options.ShowSpaces = editor.ShowWhitespace;
        _editor.Options.ShowTabs = editor.ShowWhitespace;

        // A file the solution's .editorconfig gives other indentation is adjusted once that is read.
        _ = ApplyEditorConfigIndentationAsync(settings);

        AutoCloseBrackets = editor.AutoCloseBrackets;

        // A language may override the general setting for its own files.
        var language = LanguageIdFor(_document.FilePath);

        AutoFormatWhileTyping = language is null
            ? editor.FormatWhileTyping
            : settings.GetLanguageSetting(
                  language, "FormatWhileTyping", editor.FormatWhileTyping ? "true" : "false")
              == "true";
    }

    /// <summary>The language id a file belongs to, for its own settings.</summary>
    private static string? LanguageIdFor(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".vb" => "vb",
            ".cs" => "csharp",
            ".html" or ".htm" => "html",
            ".css" => "css",
            ".vbhtml" => "vbhtml",
            _ => null
        };

    /// <summary>
    /// The characters that take the highlighted entry and then type themselves.
    /// </summary>
    /// <remarks>
    /// What Visual Basic has always done, and what makes the list feel like
    /// help rather than an obstacle: "Console.Wr" followed by a dot gives
    /// Console.WriteLine. — the entry is taken and the dot arrives after it.
    ///
    /// Each of these ends a name: nobody types a dot in the middle of one, so
    /// a dot means the word is finished whatever the list is showing. A letter
    /// is not here, because a letter is how the word being typed keeps going.
    /// </remarks>
    internal static IReadOnlyDictionary<Key, string> CommitCharactersForTests => CommitCharacters;

    private static readonly Dictionary<Key, string> CommitCharacters = new()
    {
        [Key.Space] = " ",
        [Key.OemPeriod] = ".",
        [Key.OemOpenBrackets] = "(",
        [Key.OemComma] = ",",
    };

    /// <summary>
    /// Keys the completion list answers to beyond its own.
    /// </summary>
    /// <remarks>
    /// Tab and Enter are the list's own — AvaloniaEdit commits on both — so
    /// only the characters that also have to be typed are handled here. One
    /// typed when nothing is highlighted is only itself.
    /// </remarks>
    private void OnCompletionKeyDown(object? sender, KeyEventArgs e)
    {
        if (_completionWindow is null) return;

        if (e.KeyModifiers != KeyModifiers.None) return;

        if (!CommitCharacters.TryGetValue(e.Key, out var character)) return;

        if (_completionWindow.CompletionList.SelectedItem is null) return;

        // Committed first, then the character: the other order would insert it
        // into the word being replaced.
        _completionWindow.CompletionList.RequestInsertion(e);

        _editor.Document.Insert(_editor.CaretOffset, character);

        e.Handled = true;
    }

    /// <summary>
    /// Presses a key on the completion list, for the tests.
    ///
    /// Returns whether there was an entry to take: a headless run has no
    /// screen to put the popup on, so there often is not.
    /// </summary>
    internal bool AcceptCompletionWithForTests(Key key)
    {
        if (_completionWindow?.CompletionList.SelectedItem is null) return false;

        OnCompletionKeyDown(this, new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key
        });

        return true;
    }

    internal bool AcceptCompletionWithSpaceForTests() =>
        AcceptCompletionWithForTests(Key.Space);

    private OverloadInsightWindow? _signatureWindow;

    internal int SignatureHelpCountForTests => _signatureWindow?.Provider?.Count ?? 0;

    /// <summary>
    /// Which parameter signature help is showing bold, or -1 when nothing is
    /// showing: what tells a user with five arguments typed where they are.
    /// </summary>
    internal int SignatureActiveParameterForTests =>
        (_signatureWindow?.Provider as DescriptionOverloads)?.ActiveParameterForTests ?? -1;

    /// <summary>
    /// Shows what the call being written expects.
    ///
    /// Typing an open bracket used to show nothing at all, so the parameters
    /// had to be found somewhere else — which is exactly the moment the
    /// answer is needed.
    /// </summary>
    private async Task ShowSignatureHelpAsync()
    {
        var request = _signatureRequests.Begin(_editor);
        _signatureWindow?.Close();
        _signatureWindow = null;

        // Finish routing the initiating keystroke before presenting a popup.
        await Task.Yield();

        var described = await _shell
            .DescribeCallAsync(_document.FilePath, request.Position, request.Text)
            .ConfigureAwait(true);

        if (!_signatureRequests.IsCurrent(_editor, request)) return;
        if (described is null || described.Overloads.Count == 0) return;

        _signatureWindow = new OverloadInsightWindow(_editor.TextArea)
        {
            Provider = new DescriptionOverloads(described)
        };

        _signatureWindow.Closed += (_, _) => _signatureWindow = null;

        // Up and down step through the overloads, as they do in Visual
        // Studio; without this a call with three forms shows only the first.
        _signatureWindow.KeyDown += OnSignatureKeyDown;

        _signatureWindow.Show();
    }

    /// <summary>
    /// Keys the call help answers to.
    ///
    /// Up and down walk the overloads. Escape closes it, which is what any
    /// window offering itself unasked should do.
    /// </summary>
    private void OnSignatureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_signatureWindow?.Provider is not { } provider) return;

        switch (e.Key)
        {
            case Key.Up:
                provider.SelectedIndex =
                    (provider.SelectedIndex - 1 + provider.Count) % provider.Count;
                e.Handled = true;
                break;

            case Key.Down:
                provider.SelectedIndex = (provider.SelectedIndex + 1) % provider.Count;
                e.Handled = true;
                break;

            case Key.Escape:
                _signatureWindow.Close();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Feeds the described overloads to the window AvaloniaEdit draws.
    ///
    /// It knows nothing of Visual Basic: it is handed descriptions, and the
    /// same class serves whatever language comes next.
    /// </summary>
    private sealed class DescriptionOverloads : IOverloadProvider
    {
        private readonly Basalt.Extensibility.SymbolDescriptionSet _set;
        private int _selected;

        public DescriptionOverloads(Basalt.Extensibility.SymbolDescriptionSet set)
        {
            _set = set;
            _selected = Math.Clamp(set.Active, 0, set.Overloads.Count - 1);
        }

        public int SelectedIndex
        {
            get => _selected;
            set
            {
                _selected = Math.Clamp(value, 0, _set.Overloads.Count - 1);

                Changed(nameof(SelectedIndex));
                Changed(nameof(CurrentHeader));
                Changed(nameof(CurrentContent));
                Changed(nameof(CurrentIndexText));
            }
        }

        public int Count => _set.Overloads.Count;

        /// <summary>Which parameter of the shown overload is bold, for a test to read.</summary>
        internal int ActiveParameterForTests => _set.Overloads[_selected].ActiveParameter;

        /// <summary>"1 of 3", so more overloads are known to exist.</summary>
        public string CurrentIndexText => Count > 1 ? $"{_selected + 1} of {Count}" : "";

        public object CurrentHeader =>
            new SymbolDescriptionView(_set.Overloads[_selected]);

        // Everything is in the header: splitting it would put the parameter
        // list in a second box that scrolls separately.
        public object? CurrentContent => null;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Changed(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly ToolTip _hover = new();
    private CancellationTokenSource? _hoverRequest;

    /// <summary>
    /// What a symbol is, shown by resting the pointer on it.
    ///
    /// There was none at all: the language service could answer and nothing
    /// asked. It is how you find out what something is without leaving the
    /// line you are reading.
    /// </summary>
    private void InstallHover()
    {
        var view = _editor.TextArea.TextView;

        // On the tunnelling event as well: something between the pointer and
        // the text view can handle the bubbling one first, and then the hover
        // never arrives.
        view.AddHandler(
            AvaloniaEdit.Rendering.TextView.PreviewPointerHoverEvent,
            (object? _, PointerEventArgs e) => Guarded.Run(
                () => ShowHoverAsync(e.GetPosition(view)), _ => { }, "editor"));

        view.PointerHover += (_, e) =>
        {
            Trace("pointer rested");

            Guarded.Run(() => ShowHoverAsync(e.GetPosition(view)), _ => { }, "editor");
        };

        // Moving on dismisses it: a tooltip left behind describes whatever
        // used to be under the pointer.
        view.PointerHoverStopped += (_, _) => HideHover();
        view.PointerExited += (_, _) => HideHover();
    }

    /// <summary>
    /// Describes what is under the caret, as resting the pointer there would.
    ///
    /// The pointer is not the only way to ask: a hover needs a hand on the
    /// mouse, and the answer is wanted most while typing.
    /// </summary>
    internal Task<bool> ShowHoverAtCaretAsync() => ShowHoverAtAsync(_editor.CaretOffset);

    /// <summary>Shows the tooltip for an offset.</summary>
    internal async Task<bool> ShowHoverAtAsync(int offset)
    {
        var description = await _shell
            .DescribeSymbolAsync(_document.FilePath, offset, _editor.Text)
            .ConfigureAwait(true);

        if (description is null) return false;

        _hover.Content = new SymbolDescriptionView(description);

        ToolTip.SetTip(_editor, _hover);
        ToolTip.SetIsOpen(_editor, true);

        return ToolTip.GetIsOpen(_editor);
    }

    private void HideHover()
    {
        _hoverRequest?.Cancel();

        ToolTip.SetIsOpen(_editor, false);
    }

    /// <summary>Asks what the symbol under a point is, and says so.</summary>
    private async Task ShowHoverAsync(Avalonia.Point point)
    {
        if (HoverYieldsToDebugger?.Invoke() == true) return;

        var view = _editor.TextArea.TextView;

        var position = view.GetPositionFloor(point + view.ScrollOffset);

        if (position is not { } at)
        {
            Trace("the pointer is not over any text");
            return;
        }

        var offset = _editor.Document.GetOffset(at.Location);

        // A fresh request cancels the one before it: the pointer moves faster
        // than the compiler answers.
        _hoverRequest?.Cancel();
        _hoverRequest = new CancellationTokenSource();

        var token = _hoverRequest.Token;

        var description = await _shell
            .DescribeSymbolAsync(_document.FilePath, offset, _editor.Text)
            .ConfigureAwait(true);

        if (token.IsCancellationRequested)
        {
            Trace("the pointer moved before the answer came");
            return;
        }

        if (description is null)
        {
            Trace($"nothing to say about offset {offset}");
            return;
        }

        Trace($"describing '{description.PlainSignature}'");

        // The same control the call help uses: they are the same information
        // asked two ways, and drawing them separately made two things to keep
        // in step.
        _hover.Content = new SymbolDescriptionView(description);

        ToolTip.SetTip(_editor, _hover);
        ToolTip.SetIsOpen(_editor, true);
    }


    private CancellationTokenSource? _completionDebounce;

    /// <summary>
    /// Asks for completion once typing pauses.
    ///
    /// Typing seven letters used to make seven requests, and five of them
    /// were still in flight when the next began: they answer in whatever
    /// order they finish, and the last to arrive wins. After "Console." that
    /// meant the 3854 names in scope replacing Console's own members.
    /// </summary>
    /// <summary>
    /// How long typing has to pause before completion is asked for.
    /// </summary>
    /// <remarks>
    /// Short enough not to be felt. It was 180ms, which is long enough that a
    /// list asked for on the first letter of a word arrives after the second
    /// has been typed — the pause everyone notices and nobody can name.
    ///
    /// Not zero: the cancellation below stops a stale answer from winning, but
    /// it cannot stop the request being made, and a request per keystroke is
    /// work Roslyn does and throws away. Forty milliseconds is under the
    /// threshold where a delay reads as one and still collapses a burst of
    /// typing into a single ask.
    /// </remarks>
    private const int CompletionPauseMilliseconds = 40;

    /// <summary>
    /// Whether the caret follows a dot typed right after an expression in a
    /// template's markup, where it may as well end a sentence ("@Model.Name.").
    /// </summary>
    /// <remarks>
    /// The members are still offered, but none is selected: in a template a
    /// space, a comma or a full stop commits the selection, and committing a
    /// member into a sentence is worse than offering nothing. The arrow keys
    /// or a click select one, and Enter or Tab then commit it.
    /// </remarks>
    private bool AfterTrailingDotInMarkup() =>
        IsTrailingDotInMarkup(_document.FilePath, _editor.Text, _editor.CaretOffset);

    internal static bool IsTrailingDotInMarkup(string path, string text, int caret)
    {
        if (!path.EndsWith(".vbhtml", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".vbrazor", StringComparison.OrdinalIgnoreCase))
            return false;

        if (caret <= 0 || caret > text.Length || text[caret - 1] != '.') return false;

        try
        {
            return Basalt.Razor.Vb.VbHtmlCodeRegions.IsTrailingDotOfExpression(text, caret);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A template the parser cannot read keeps the ordinary selection.
            return false;
        }
    }

    /// <summary>
    /// The entry selected when the list opens. With nothing typed yet, the one
    /// the language service preselects — the declared type after "= New " —
    /// and, when it names none after a space, none at all: the list is only a
    /// suggestion then, and a space or a parenthesis typed next must not
    /// commit whatever sorted first. Otherwise the best match of what was
    /// typed, which the matcher put first.
    /// </summary>
    private static ICompletionData? InitialSelection(
        IList<ICompletionData> data, string typed, char? trigger)
    {
        if (typed.Length == 0)
        {
            var preselected = data.OfType<EditorCompletionData>().FirstOrDefault(entry => entry.Item.IsPreselected);

            if (preselected is not null) return preselected;
            if (trigger == ' ') return null;
        }

        return data.FirstOrDefault();
    }

    /// <summary>
    /// Replaces what a committed entry wrote with what Roslyn says committing
    /// it writes (GetChangeAsync), as Visual Studio commits: the list filters
    /// on StringBuilder and the file needs Text.StringBuilder.
    /// </summary>
    /// <remarks>
    /// The filter text is written at once, so committing never waits, and the
    /// answer replaces it only while that text is still there, where it was
    /// written: a commit character typed after it, "." or "(", is kept. The
    /// edit is applied only when Roslyn's change starts where the entry was
    /// written. An override after "Public Overrides " does: Roslyn replaces
    /// the entry with the whole member and its MyBase call, as Visual Studio
    /// writes it.
    /// </remarks>
    private void OnCompletionCommitted(EditorCompletionData entry, int start, string written)
    {
        if (entry.Item.ResolveCommit is not { } resolve) return;

        var document = _editor.Document;

        Guarded.Run(async () =>
        {
            var commit = await resolve(CancellationToken.None).ConfigureAwait(true);

            if (commit is null || commit.Start != start || commit.Text == written) return;

            if (_editor.Document != document || start + written.Length > document.TextLength ||
                document.GetText(start, written.Length) != written)
                return;

            var caretAfter = _editor.CaretOffset == start + written.Length;

            document.Replace(start, written.Length, commit.Text);

            // Where Roslyn puts the caret, inside what it wrote (between the
            // parentheses of a call, say), when the caret had not moved on.
            if (caretAfter)
            {
                var within = commit.Caret is { } caret ? caret - commit.Start : commit.Text.Length;

                _editor.CaretOffset = start + Math.Clamp(within, 0, commit.Text.Length);
            }

            _document.Text = _editor.Text;
        },
        _shell.WriteOutput, "editor");
    }

    /// <summary>Drops a completion list that is queued or on its way.</summary>
    private void CancelPendingCompletion()
    {
        _completionDebounce?.Cancel();
        _completionRequests.Invalidate();
    }

    private void RequestCompletionAfterPause()
    {
        _completionDebounce?.Cancel();
        _completionDebounce = new CancellationTokenSource();

        var token = _completionDebounce.Token;

        Guarded.Run(async () =>
        {
            await Task.Delay(CompletionPauseMilliseconds, token).ConfigureAwait(true);

            if (token.IsCancellationRequested) return;

            await ShowCompletionAsync(token).ConfigureAwait(true);
        },
        _ => { }, "editor");
    }

    /// <summary>
    /// Whether to write to the output pane what completion is doing.
    ///
    /// Set BASALT_TRACE_COMPLETION to see it. Off by default: this is for
    /// finding out why a list did not appear on a machine that is not the
    /// one the tests run on.
    /// </summary>
    private static readonly bool TraceCompletion =
        Environment.GetEnvironmentVariable("BASALT_TRACE_COMPLETION") is { Length: > 0 };

    private void Trace(string message)
    {
        if (TraceCompletion) _shell.WriteOutput($"[completion] {message}");
    }

    internal Task ShowCompletionForTestsAsync() => ShowCompletionAsync();

    internal string? SelectedCompletionForTests => _completionWindow?.CompletionList.SelectedItem?.Text;

    internal Task ShowSignatureHelpForTestsAsync() => ShowSignatureHelpAsync();

    private async Task ShowCompletionAsync(CancellationToken ct = default, char? trigger = null)
    {
        CompletionRequestsForTests++;
        var request = _completionRequests.Begin(_editor);

        // Keep a cached Roslyn answer from opening a popup inside text input.
        await Task.Yield();

        // The editor's text is newer than the workspace's copy while typing.
        var completions = await _shell
            .GetCompletionsAsync(_document.FilePath, request.Position, request.Text, trigger)
            .ConfigureAwait(true);

        Trace($"asked at {request.Position}, got {completions.Count}");

        if (ct.IsCancellationRequested)
        {
            Trace("cancelled while waiting");
            return;
        }

        if (!_completionRequests.IsCurrent(_editor, request))
        {
            Trace("document, caret or latest request changed while waiting");
            return;
        }

        if (completions.Count == 0)
        {
            Trace("nothing to offer");
            return;
        }

        // What has been typed so far narrows and orders the list: with a
        // couple of letters typed, the best match should be selected rather
        // than whatever happens to sort first.
        var typed = WordBeforeCaret();

        var ranked = CompletionMatcher.Filter(completions, typed);

        LastCompletionCountForTests = ranked.Count;

        if (ranked.Count == 0)
        {
            Trace($"nothing matched '{typed}'");
            return;
        }

        _completionWindow?.Close();
        var window = new CompletionWindow(_editor.TextArea)
        {
            // The window replaces the word being typed, not just what follows
            // the caret; without this the letters already typed are doubled.
            StartOffset = _editor.CaretOffset - typed.Length
        };
        _completionWindow = window;
        _completionCandidates = completions;

        // AvaloniaEdit would narrow the entries it holds by its own rules, over
        // the list as it was when it opened. The list is narrowed here instead,
        // over every candidate, so AvaloniaEdit's filter is off.
        window.CompletionList.IsFiltering = false;

        ShowEntries(window, ranked, typed, trigger, keepChoice: false);

        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_completionWindow, window)) return;

            _completionWindow = null;
            _completionCandidates = null;
            _completionHighlightMoved = false;
        };

        // VB commits from layout-translated text input. Other providers keep
        // the existing key-based fallback.
        if (_document.Language != SourceLanguage.VisualBasic)
            _completionWindow.CompletionList.KeyDown += OnCompletionKeyDown;

        _completionWindow.Show();

        Trace($"showing {ranked.Count} for '{typed}'");
    }

    /// <summary>
    /// The most entries the list holds. Cut after filtering, and high enough
    /// that a statement offers its names in full: Roslyn gives some 3,500 for
    /// a blank line, and a cap below that drops the locals, which sort late.
    /// </summary>
    private const int MaxListedEntries = 5000;

    /// <summary>
    /// Shows the entries that matched. The best is selected, as the caller
    /// chooses, unless the user chose an entry and it is still shown.
    /// </summary>
    /// <param name="keepChoice">Whether a highlight the user moved is kept, when its entry is still listed.</param>
    private void ShowEntries(
        CompletionWindow window, IReadOnlyList<CompletionMatch> ranked, string typed, char? trigger, bool keepChoice)
    {
        var data = window.CompletionList.CompletionData;

        // Read before the list changes: the refresh replaces the entries, and
        // the box forgets its selection with them.
        var chosen = keepChoice ? window.CompletionList.SelectedItem as EditorCompletionData : null;

        data.Clear();

        foreach (var match in ranked.Take(MaxListedEntries))
            data.Add(new EditorCompletionData(match.Item, OnCompletionCommitted));

        // The list box reads the collection it was given, and the list's
        // CompletionData is a plain List that says nothing when it changes
        // (measured: System.Collections.Generic.List over ICompletionData), so
        // left as it was the box keeps the count it had and fails on the entries
        // that went. It is given the entries again. Measured at 1 to 5 ms for
        // the full list, so the reset stays.
        if (window.CompletionList.ListBox is { } listBox)
        {
            listBox.ItemsSource = null;
            listBox.ItemsSource = data;
        }

        var kept = chosen is null
            ? null
            : data.OfType<EditorCompletionData>().FirstOrDefault(entry => entry.Item.DisplayText == chosen.Item.DisplayText);

        _completionHighlightMoved = kept is not null;

        window.CompletionList.SelectedItem = AfterTrailingDotInMarkup()
            ? null
            : kept ?? InitialSelection(data, typed, trigger);
    }

    /// <summary>
    /// Narrows the open list to the name being written now, over every
    /// candidate the language service gave for the word.
    /// </summary>
    /// <remarks>
    /// Called as each letter is typed and after a deletion, so the list is
    /// always what the text says. It closes when nothing matches, when the caret
    /// has gone back before the word, or when the word is no longer a name.
    /// </remarks>
    private void RefreshCompletionList()
    {
        var window = _completionWindow;

        if (window is null || _completionCandidates is null) return;

        var caret = _editor.CaretOffset;

        if (caret < window.StartOffset)
        {
            window.Close();
            return;
        }

        var text = _editor.Text;

        // The list belongs to the word it was opened on. A character that is not
        // part of a name in this file ends that word, and the list with it.
        if (CompletionWord.StartOf(_document.FilePath, text, caret) != window.StartOffset)
        {
            Trace("the word at the caret is no longer the one the list was opened on");
            window.Close();
            return;
        }

        var typed = text[window.StartOffset..caret];

        var ranked = CompletionMatcher.Filter(_completionCandidates, typed);

        LastCompletionCountForTests = ranked.Count;

        if (ranked.Count == 0)
        {
            Trace($"nothing matches '{typed}' any longer");
            window.Close();
            return;
        }

        ShowEntries(window, ranked, typed, trigger: null, keepChoice: _completionHighlightMoved);
    }

    /// <summary>
    /// The name being typed, which the completion list filters on and replaces:
    /// an identifier in Visual Basic, a property or markup name with its dashes,
    /// a directive attribute with its "@" (see <see cref="CompletionWord"/>).
    ///
    /// Empty right after a dot, where every member is a candidate.
    /// </summary>
    private string WordBeforeCaret()
    {
        var text = _editor.Text;
        var caret = Math.Clamp(_editor.CaretOffset, 0, text.Length);

        return text[CompletionWord.StartOf(_document.FilePath, text, caret)..caret];
    }

}
