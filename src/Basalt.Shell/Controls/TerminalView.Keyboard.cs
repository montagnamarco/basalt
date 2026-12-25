using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

// What the keyboard and the clipboard do: keys become the bytes a program expects, text is typed or pasted.
public sealed partial class TerminalView
{
    /// <summary>
    /// Puts the selected text on the clipboard. Only what the person selected
    /// is copied, not the whole screen.
    /// </summary>
    private async Task CopySelectionAsync()
    {
        var selected = SelectedText;
        if (selected is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(selected));

        await clipboard.SetDataAsync(transfer);
    }

    /// <summary>
    /// Types the clipboard's text into the shell, as if the person had typed it.
    /// </summary>
    private async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        var text = await clipboard.TryGetTextAsync();

        // The clipboard answers asynchronously, and the terminal may have been
        // closed while it did.
        if (_disposed || string.IsNullOrEmpty(text)) return;

        SendInput(TerminalPaste.Prepare(text, _screen.Modes.BracketedPaste));
    }

    /// <summary>Sends typed or pasted input to the program, and brings the view back to the newest output.</summary>
    private void SendInput(string text)
    {
        _pty.Write(text);
        ReturnToLiveView();
    }

    private void ReturnToLiveView()
    {
        if (_pinnedTopLine is null) return;

        _pinnedTopLine = null;
        RequestFrame();
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;

        // Text arrived, so the Option key composed a character and is not an Escape prefix.
        _pendingOptionKey = null;

        var prefix = _altHeld && !IsMacOs ? "\u001b" : "";
        SendInput(prefix + e.Text);
        e.Handled = true;
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftAlt or Key.RightAlt) _altHeld = false;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Ctrl and Alt together are AltGr on Windows, which composes characters and prefixes nothing.
        _altHeld = e.KeyModifiers.HasFlag(KeyModifiers.Alt) && !e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (HandleClipboardShortcut(e)) return;

        var sequence = TerminalKeyEncoder.Encode(e.Key, e.KeyModifiers, _screen.Modes, optionComposesText: IsMacOs);

        if (sequence is null)
        {
            HoldOptionKeyForComposition(e);
            return;
        }

        // Ctrl+C interrupts: the connection also signals the program when the terminal cannot.
        if (sequence == "\u0003") _pty.Interrupt();
        else _pty.Write(sequence);

        ReturnToLiveView();
        e.Handled = true;
    }

    /// <summary>
    /// On macOS an Option+letter may compose a character, which arrives as text after the key; only when none does
    /// is the key the Escape prefix a program expects for Alt. The text event comes in the same pass of the event
    /// loop, so a job queued behind it runs after it has had its chance.
    /// </summary>
    private void HoldOptionKeyForComposition(KeyEventArgs e)
    {
        if (!IsMacOs || !e.KeyModifiers.HasFlag(KeyModifiers.Alt) || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

        var withoutComposition = TerminalKeyEncoder.Encode(e.Key, e.KeyModifiers, _screen.Modes, optionComposesText: false);
        if (withoutComposition is null) return;

        _pendingOptionKey = withoutComposition;
        Dispatcher.UIThread.Post(SendOptionKeyIfNothingComposed, DispatcherPriority.Input);
    }

    private void SendOptionKeyIfNothingComposed()
    {
        if (_pendingOptionKey is not { } sequence || _disposed) return;

        _pendingOptionKey = null;
        SendInput(sequence);
    }

    /// <summary>Copy and paste: Cmd+C and Cmd+V on macOS, Ctrl+Shift+C and Ctrl+Shift+V elsewhere, and Ctrl+C with a selection.</summary>
    private bool HandleClipboardShortcut(KeyEventArgs e)
    {
        var modifiers = e.KeyModifiers;
        var copyChord = IsMacOs
            ? modifiers == KeyModifiers.Meta
            : modifiers == (KeyModifiers.Control | KeyModifiers.Shift);
        var plainControl = !IsMacOs && modifiers == KeyModifiers.Control;

        if (e.Key == Key.V && copyChord)
        {
            Guarded.Run(PasteAsync, ReportFailure, "terminal paste");
            e.Handled = true;
            return true;
        }

        var copies = e.Key == Key.C && (copyChord || (plainControl && SelectedText is not null));
        if (!copies) return false;

        // The text is read before the copy first waits, so the selection can go at once: the next Ctrl+C has to
        // interrupt the program, not copy the same text again.
        Guarded.Run(CopySelectionAsync, ReportFailure, "terminal copy");
        if (plainControl) ClearSelection();

        e.Handled = true;

        return true;
    }
}
