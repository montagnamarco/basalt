using System.Security.Cryptography;
using System.Text;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using Basalt.Core.Model;
using Basalt.Core.Localization;
using Basalt.Workspace;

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
    internal bool IsEmbeddedDebugSource { get; init; }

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
        _ = QueueRecoveryCheckpointAsync();
    }

    /// <summary>The document is open in the visual designer rather than the text editor.</summary>
    public bool OpenInDesigner { get; }
    internal string? OwningProjectPath { get; init; }
    internal string? LinkedProjectFilePath { get; init; }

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
    internal bool HasDiskBaseline { get; set; }
    internal EditorRecoveryCheckpoint? RecoveryCheckpoint { get; set; }

    private Task QueueRecoveryCheckpointAsync() => RecoveryCheckpoint?.Update(() =>
    {
        var baseline = OriginalText;
        var current = Text;
        if (string.Equals(baseline, current, StringComparison.Ordinal))
            return null;

        return new EditorRecoveryCheckpoint.Revision(
            FilePath, baseline, current, OpenInDesigner, OwningProjectPath, LinkedProjectFilePath);
    }) ?? Task.CompletedTask;

    /// <summary>
    /// Records that the text on disk now matches this document.
    ///
    /// Updates the dirty-state baseline after the current text has been saved.
    /// </summary>
    public void MarkSaved()
    {
        SetSavedBaseline(Text);
        IsModified = false;
        _ = QueueRecoveryCheckpointAsync();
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
        _ = QueueRecoveryCheckpointAsync();
    }

    partial void OnIsModifiedChanged(bool value) => OnPropertyChanged(nameof(Title));

    /// <summary>How many times a save waits out a file another program has open.</summary>
    private const int SaveAttempts = 10;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private sealed record SaveSnapshot(Encoding Encoding, byte[]? Digest);

    internal Func<Task>? BeforeSavePublishForTests { get; set; }

    /// <summary>
    /// Raised once the file is written, by whichever path saved it: Save, Save All, a designer
    /// writing a form's code, or a run that saves first. Possibly off the interface thread.
    /// </summary>
    public event EventHandler? Saved;

    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (IsReadOnly) return;

        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var text = Text;
            var path = PathIdentity.Canonical(FilePath);
            var baseline = HasDiskBaseline ? OriginalText : null;
            await WriteWithRetryAsync(path, text, baseline, ct).ConfigureAwait(false);
            UpdateSavedText(text);
            NotifySaved();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal Task WriteCopyAsync(string path, CancellationToken ct = default)
    {
        var destination = Path.GetFullPath(path);
        if (PathIdentity.Same(FilePath, destination) || File.Exists(destination) || Directory.Exists(destination))
            throw new IOException(Localizer.Get(StringKeys.DocumentCopyDestinationExists, destination));

        var snapshot = new SaveSnapshot(CopyEncoding(), null);
        return StageAndPublishAsync(destination, Text, snapshot, ct);
    }

    private Encoding CopyEncoding()
    {
        var fallback = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var extension = Path.GetExtension(FilePath);
        if (!extension.Equals(".axaml", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".xaml", StringComparison.OrdinalIgnoreCase))
            return fallback;

        try
        {
            // Read only the declaration so a partially edited view can still be exported.
            using var reader = XmlReader.Create(new StringReader(Text));
            if (!reader.Read() || reader.NodeType != XmlNodeType.XmlDeclaration)
                return fallback;

            return reader.GetAttribute("encoding")?.ToLowerInvariant() switch
            {
                "utf-16" or "utf-16le" => Encoding.Unicode,
                "utf-16be" => Encoding.BigEndianUnicode,
                "utf-32" or "utf-32le" => Encoding.UTF32,
                "utf-32be" => new UTF32Encoding(bigEndian: true, byteOrderMark: true),
                _ => fallback
            };
        }
        catch (XmlException)
        {
            return fallback;
        }
    }

    private async Task WriteWithRetryAsync(string path, string text, string? baseline, CancellationToken ct)
    {
        SaveSnapshot? snapshot = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                snapshot ??= await ReadSaveSnapshotAsync(path, baseline, ct).ConfigureAwait(false);
                await StageAndPublishAsync(path, text, snapshot, ct).ConfigureAwait(false);
                return;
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
    }

    private async Task StageAndPublishAsync(string path, string text, SaveSnapshot snapshot, CancellationToken ct)
    {
        var exists = snapshot.Digest is not null;
        var stagedPath = Path.Combine(Path.GetDirectoryName(path)!, $".basalt-save-{Guid.NewGuid():N}.tmp");
        try
        {
            await WriteStagedFileAsync(stagedPath, text, snapshot.Encoding, ct).ConfigureAwait(false);
            if (BeforeSavePublishForTests is { } beforePublish)
                await beforePublish().ConfigureAwait(false);

            await Task.Run(() => PublishIfCurrent(stagedPath, path, snapshot.Digest, exists, ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(stagedPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task WriteStagedFileAsync(
        string path, string text, Encoding encoding, CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous,
        };
        // An interrupted save can leave this file behind, including when exporting a recovery copy.
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using var stream = new FileStream(path, options);
        await using (var writer = new StreamWriter(stream, encoding, leaveOpen: true))
        {
            await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
        }

        // Flush the complete replacement before making it visible under the document's name.
        await Task.Run(() => stream.Flush(flushToDisk: true), ct).ConfigureAwait(false);
    }

    private static void PublishStagedFile(string stagedPath, string path, bool replace)
    {
        if (!replace)
        {
            File.Move(stagedPath, path, overwrite: false);
            return;
        }

        CheckWritable(path);
        if (OperatingSystem.IsWindows())
        {
            File.Replace(stagedPath, path, destinationBackupFileName: null);
            return;
        }

        File.SetUnixFileMode(stagedPath, File.GetUnixFileMode(path));
        File.Move(stagedPath, path, overwrite: true);
    }

    private static void CheckWritable(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            throw new UnauthorizedAccessException(Localizer.Get(StringKeys.SaveChangesReadOnlyFile, path));

        // Renaming in a writable directory can replace a file the user cannot edit.
        using var access = new FileStream(path, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
    }

    internal string SavedText => OriginalText;

    internal void UpdateSavedText(string text)
    {
        SetSavedBaseline(text);
        IsModified = !string.Equals(Text, text, StringComparison.Ordinal);
        _ = QueueRecoveryCheckpointAsync();
    }

    internal void RefreshCleanBuffer(string savedText)
    {
        if (IsModified || IsReadOnly) return;

        SetSavedBaseline(savedText);
        Text = savedText;
    }

    internal void NotifySaved() => Saved?.Invoke(this, EventArgs.Empty);

    private static async Task<SaveSnapshot> ReadSaveSnapshotAsync(string path, string? baseline, CancellationToken ct)
    {
        var defaultEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (!File.Exists(path))
        {
            if (baseline is not null) throw DiskConflict(path);
            return new SaveSnapshot(defaultEncoding, null);
        }

        CheckWritable(path);
        await using var stream = OpenSaveSnapshot(path);
        using var hash = SHA256.Create();
        await using var hashedStream = new CryptoStream(stream, hash, CryptoStreamMode.Read, leaveOpen: true);
        using var reader = new StreamReader(hashedStream, defaultEncoding, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        // Compare and hash the same stream so the digest represents the disk version that was checked.
        if (baseline is not null)
        {
            if (!await MatchesBaselineAsync(reader, baseline, ct).ConfigureAwait(false))
                throw DiskConflict(path);
        }
        else
        {
            await reader.ReadAsync(new char[1], ct).ConfigureAwait(false);
            await hashedStream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
        }

        return new SaveSnapshot(reader.CurrentEncoding, hash.Hash!);
    }

    private static async Task<bool> MatchesBaselineAsync(StreamReader reader, string baseline, CancellationToken ct)
    {
        var buffer = new char[4096];
        var offset = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) return offset == baseline.Length;

            if (read > baseline.Length - offset || !buffer.AsSpan(0, read).SequenceEqual(baseline.AsSpan(offset, read)))
                return false;

            offset += read;
        }
    }

    private static FileStream OpenSaveSnapshot(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 4096, useAsync: true);

    private static void PublishIfCurrent(
        string stagedPath, string path, byte[]? expected, bool replace, CancellationToken ct)
    {
        FilePublicationLock.Run(path, () =>
        {
            CheckDiskVersion(path, expected);
            ct.ThrowIfCancellationRequested();
            PublishStagedFile(stagedPath, path, replace);
        }, ct);
    }

    private static void CheckDiskVersion(string path, byte[]? expected)
    {
        if (expected is null)
        {
            if (File.Exists(path)) throw DiskConflict(path);
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var actual = SHA256.HashData(stream);
            if (!actual.AsSpan().SequenceEqual(expected)) throw DiskConflict(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw DiskConflict(path, exception);
        }
    }

    private static IOException DiskConflict(string path, Exception? inner = null) =>
        new(Localizer.Get(StringKeys.DesignerSaveDiskConflict, path), inner);

    /// <summary>A sharing or lock violation: the file is open elsewhere, not missing or read-only.</summary>
    private static bool IsHeldByAnotherProgram(IOException ex) =>
        (ex.HResult & 0xFFFF) is 32 or 33;
}
