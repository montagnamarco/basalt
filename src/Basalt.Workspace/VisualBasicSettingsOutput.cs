using System.Text;

namespace Basalt.Workspace;

/// <summary>Prepares and publishes a generated settings file without changing its encoding.</summary>
public sealed class VisualBasicSettingsOutput
{
    internal string Path { get; }
    internal string CanonicalPath { get; }
    internal byte[] Original { get; }
    internal byte[] Updated { get; }
    internal FileAttributes Attributes { get; }
    internal UnixFileMode? Mode { get; }
    /// <summary>The decoded source used to prepare this change.</summary>
    public string OriginalText { get; }
    /// <summary>The decoded source that will be published.</summary>
    public string UpdatedText { get; }

    private VisualBasicSettingsOutput(string path, string canonicalPath, byte[] original, byte[] updated,
        string originalText, string updatedText, FileAttributes attributes, UnixFileMode? mode)
    {
        Path = path;
        CanonicalPath = canonicalPath;
        Original = original;
        Updated = updated;
        OriginalText = originalText;
        UpdatedText = updatedText;
        Attributes = attributes;
        Mode = mode;
    }

    /// <summary>Whether the prepared content differs from the file read.</summary>
    public bool Changed => !Original.AsSpan().SequenceEqual(Updated);

    /// <summary>Reads the existing designer and prepares a change without writing it.</summary>
    public static Task<VisualBasicSettingsOutput> PrepareAsync(
        string path, string settingsXml, CancellationToken cancellationToken = default) =>
        PrepareTransformedAsync(path, text => VisualBasicSettingsDesigner.Update(settingsXml, text), cancellationToken);

    /// <summary>Prepares transformed text while retaining the existing file encoding and byte order mark.</summary>
    public static Task<VisualBasicSettingsOutput> PrepareTransformedAsync(
        string path, Func<string, string> transform, CancellationToken cancellationToken = default) =>
        Task.Run(() => PrepareCoreAsync(path, transform, cancellationToken), cancellationToken);

    private static async Task<VisualBasicSettingsOutput> PrepareCoreAsync(
        string path, Func<string, string> transform, CancellationToken cancellationToken)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        var canonicalPath = PathIdentity.Canonical(fullPath);
        var attributes = File.GetAttributes(canonicalPath);
        UnixFileMode? mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(canonicalPath);
        var original = await File.ReadAllBytesAsync(canonicalPath, cancellationToken).ConfigureAwait(false);
        var (encoding, preambleLength) = EncodingOf(original);
        var text = encoding.GetString(original, preambleLength, original.Length - preambleLength);
        var updatedText = transform(text);
        var content = encoding.GetBytes(updatedText);
        var updated = new byte[preambleLength + content.Length];
        original.AsSpan(0, preambleLength).CopyTo(updated);
        content.CopyTo(updated, preambleLength);
        return new VisualBasicSettingsOutput(fullPath, canonicalPath, original, updated, text, updatedText, attributes, mode);
    }

    /// <summary>Publishes a prepared change after checking its original bytes and the caller's snapshot.
    /// Changed outputs are currently refused on Windows.</summary>
    public async Task PublishAsync(
        Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken = default,
        Func<Action, CancellationToken, Task<bool>>? commit = null)
    {
        if (!Changed) return;
        Func<Action, Task<bool>>? rollbackCommit = commit is null
            ? null
            : action => commit(action, CancellationToken.None);
        var result = await VisualBasicSettingsOutputBatch.PublishAsync(
            [this], stillCurrent, cancellationToken, commit, rollbackCommit).ConfigureAwait(false);
        if (result.Status is SettingsOutputBatchStatus.Published or SettingsOutputBatchStatus.NoChanges)
            return;
        if (result.Status == SettingsOutputBatchStatus.PartialFailure)
            throw new SettingsOutputPartialFailureException(result.UncertainPaths);
        throw new InvalidOperationException("The generated settings file changed during generation.");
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

}
