using System.Text;

namespace Basalt.Workspace;

/// <summary>Prepares and publishes a generated settings file without changing its encoding.</summary>
public sealed class VisualBasicSettingsOutput
{
    private readonly string _path;
    private readonly byte[] _original;
    private readonly byte[] _updated;
    /// <summary>The decoded source used to prepare this change.</summary>
    public string OriginalText { get; }
    /// <summary>The decoded source that will be published.</summary>
    public string UpdatedText { get; }

    private VisualBasicSettingsOutput(string path, byte[] original, byte[] updated, string originalText, string updatedText)
    {
        _path = path;
        _original = original;
        _updated = updated;
        OriginalText = originalText;
        UpdatedText = updatedText;
    }

    /// <summary>Whether the prepared content differs from the file read.</summary>
    public bool Changed => !_original.AsSpan().SequenceEqual(_updated);

    /// <summary>Reads the existing designer and prepares a change without writing it.</summary>
    public static async Task<VisualBasicSettingsOutput> PrepareAsync(
        string path, string settingsXml, CancellationToken cancellationToken = default)
    {
        var original = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var (encoding, preambleLength) = EncodingOf(original);
        var text = encoding.GetString(original, preambleLength, original.Length - preambleLength);
        var updatedText = VisualBasicSettingsDesigner.Update(settingsXml, text);
        var content = encoding.GetBytes(updatedText);
        var updated = new byte[preambleLength + content.Length];
        original.AsSpan(0, preambleLength).CopyTo(updated);
        content.CopyTo(updated, preambleLength);
        return new VisualBasicSettingsOutput(path, original, updated, text, updatedText);
    }

    /// <summary>Publishes a prepared change after checking its original bytes and the caller's snapshot.</summary>
    public async Task PublishAsync(
        Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken = default,
        Func<Action, CancellationToken, Task<bool>>? commit = null)
    {
        if (!Changed) return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        var temporaryDirectory = Path.Combine(directory, ".basalt-settings-" + Guid.NewGuid().ToString("N"));
        var temporary = Path.Combine(temporaryDirectory, "output.tmp");
        var directoryCreated = false;
        var created = false;
        try
        {
            if (Directory.Exists(temporaryDirectory)) throw ChangedDuringGeneration();
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(temporaryDirectory);
            else
                Directory.CreateDirectory(temporaryDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            directoryCreated = true;

            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                created = true;
                await stream.WriteAsync(_updated, cancellationToken).ConfigureAwait(false);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(_path));

            if (!await stillCurrent(cancellationToken).ConfigureAwait(false)) throw ChangedDuringGeneration();
            var current = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(_original)) throw ChangedDuringGeneration();
            if (!await stillCurrent(cancellationToken).ConfigureAwait(false)) throw ChangedDuringGeneration();
            current = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(_original)) throw ChangedDuringGeneration();
            cancellationToken.ThrowIfCancellationRequested();

            // The recheck catches changes before publication; it cannot exclude a concurrent external write afterward.
            if (commit is null)
            {
                File.Move(temporary, _path, overwrite: true);
            }
            else if (!await commit(() => File.Move(temporary, _path, overwrite: true), cancellationToken).ConfigureAwait(false))
            {
                throw ChangedDuringGeneration();
            }
        }
        finally
        {
            try
            {
                if (created && File.Exists(temporary)) File.Delete(temporary);
                if (directoryCreated) Directory.Delete(temporaryDirectory);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static (Encoding Encoding, int PreambleLength) EncodingOf(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            return (new UTF8Encoding(false, true), 3);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 })
            || bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }))
            throw new InvalidDataException("The generated settings encoding is not supported.");
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
            return (new UnicodeEncoding(false, false, true), 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
            return (new UnicodeEncoding(true, false, true), 2);
        return (new UTF8Encoding(false, true), 0);
    }

    private static InvalidOperationException ChangedDuringGeneration() =>
        new("The generated settings file changed during generation.");
}
