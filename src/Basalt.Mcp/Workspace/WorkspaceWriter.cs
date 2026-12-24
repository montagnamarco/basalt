using System.Text;
using Basalt.Core.Text;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Workspace;

/// <summary>One file's text before and after a change; a null original is a file to create.</summary>
internal sealed record FileEdit(string FullPath, string? OriginalText, string NewText);

/// <summary>
/// Writes a change of several files, or none of it.
///
/// Every file is checked before the first is written: it must still hold the
/// text the change was computed from, and be in an encoding that survives
/// being written back.
/// </summary>
internal sealed class WorkspaceWriter(AiWorkspaceSandbox sandbox)
{
    public async Task WriteAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct)
    {
        var prepared = new List<(string Path, byte[]? Before, byte[] After)>();

        foreach (var edit in edits)
            prepared.Add(await PrepareAsync(edit, ct).ConfigureAwait(false));

        var written = new List<(string Path, byte[]? Before)>();

        try
        {
            foreach (var (path, before, after) in prepared)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                written.Add((path, before));

                // Not cancellable: stopping between two files leaves code that does not compile.
                await File.WriteAllBytesAsync(path, after, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Restore(written);
            throw new AiToolException($"Nothing was changed: {error.Message}");
        }
    }

    private async Task<(string Path, byte[]? Before, byte[] After)> PrepareAsync(FileEdit edit, CancellationToken ct)
    {
        var path = sandbox.ResolveForWrite(edit.FullPath);
        var relative = sandbox.Relative(path);

        if (edit.OriginalText is null)
        {
            if (File.Exists(path) || Directory.Exists(path))
                throw new AiToolException($"'{relative}' already exists. Nothing was changed.");

            return (path, null, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(edit.NewText));
        }

        if (!File.Exists(path))
            throw new AiToolException($"'{relative}' no longer exists. Nothing was changed.");

        var before = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var encodingName = FileEncoding.Detect(before);

        // Read as UTF-8, a Windows-1252 file has already lost its accented
        // letters: writing the text back would make the loss permanent.
        if (encodingName == "Windows-1252")
            throw new AiToolException($"'{relative}' is not UTF-8. Convert it first; nothing was changed.");

        var encoding = FileEncoding.For(encodingName);
        var preamble = encoding.GetPreamble();

        if (encoding.GetString(before, preamble.Length, before.Length - preamble.Length) != edit.OriginalText)
            throw new AiToolException($"'{relative}' changed meanwhile. Read it again; nothing was changed.");

        return (path, before, [.. preamble, .. encoding.GetBytes(edit.NewText)]);
    }

    private static void Restore(IEnumerable<(string Path, byte[]? Before)> written)
    {
        foreach (var (path, before) in written)
        {
            try
            {
                if (before is null) File.Delete(path);
                else File.WriteAllBytes(path, before);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new AiToolException($"The change failed halfway and '{path}' could not be restored: {error.Message}");
            }
        }
    }
}
