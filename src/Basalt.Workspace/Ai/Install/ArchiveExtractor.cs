using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace Basalt.Workspace.Ai.Install;

/// <summary>The archive formats the release assets use.</summary>
internal enum ArchiveKind { Zip, TarGz }

/// <summary>
/// Unpacks a downloaded archive without trusting it.
///
/// An archive names its own destinations, so an entry called
/// <c>../../.ssh/authorized_keys</c> or a symlink to <c>/etc</c> would write
/// outside the folder it was given. Every entry is resolved against the
/// destination and refused if it does not stay inside, and the bytes actually
/// written are counted against a budget, because the sizes an archive declares
/// are as untrusted as its names.
/// </summary>
internal static class ArchiveExtractor
{
    private const int MaximumEntries = 50_000;

    private const UnixFileMode ExecutableBits =
        UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static ArchiveKind KindOf(string assetName)
    {
        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return ArchiveKind.Zip;

        if (assetName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || assetName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return ArchiveKind.TarGz;

        throw new ComponentInstallException(ComponentInstallError.ArchiveInvalid, assetName);
    }

    public static void Extract(
        string archivePath,
        ArchiveKind kind,
        string destination,
        long maximumBytes,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destination);

        var budget = new ExtractionBudget(maximumBytes, progress);
        var root = Path.GetFullPath(destination);

        try
        {
            if (kind == ArchiveKind.Zip) ExtractZip(archivePath, root, budget, ct);
            else ExtractTarGz(archivePath, root, budget, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException
                                      or NotSupportedException)
        {
            throw new ComponentInstallException(ComponentInstallError.ArchiveInvalid, ex.Message, ex);
        }
    }

    private static void ExtractZip(string archivePath, string root, ExtractionBudget budget, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(archivePath);

        if (archive.Entries.Count > MaximumEntries)
            throw new ComponentInstallException(ComponentInstallError.TooLarge, "Too many entries.");

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            var name = entry.FullName.Replace('\\', '/');
            var target = ResolveInside(root, name);

            if (target is null) continue;

            var isDirectory = name.EndsWith('/');
            var unixMode = entry.ExternalAttributes >> 16;

            if (isDirectory)
            {
                CreateDirectoryInside(root, target);
                continue;
            }

            budget.Reserve(entry.Length);

            using var content = entry.Open();

            if ((unixMode & 0xF000) == 0xA000)
            {
                CreateSymlink(root, target, ReadSmallText(content, budget));
                continue;
            }

            WriteFile(root, target, content, budget, ct, ModeOf(unixMode));
        }
    }

    private static void ExtractTarGz(string archivePath, string root, ExtractionBudget budget, CancellationToken ct)
    {
        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);

        var entries = 0;

        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();

            if (++entries > MaximumEntries)
                throw new ComponentInstallException(ComponentInstallError.TooLarge, "Too many entries.");

            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;

            var target = ResolveInside(root, entry.Name.Replace('\\', '/'));

            if (target is null) continue;

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    CreateDirectoryInside(root, target);
                    break;

                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    budget.Reserve(entry.Length);

                    if (entry.DataStream is null)
                    {
                        WriteFile(root, target, Stream.Null, budget, ct, ModeOf((int)entry.Mode));
                        break;
                    }

                    WriteFile(root, target, entry.DataStream, budget, ct, ModeOf((int)entry.Mode));
                    break;

                case TarEntryType.SymbolicLink:
                    CreateSymlink(root, target, entry.LinkName);
                    break;

                default:
                    // Hard links alias another entry, devices and pipes are not files: none belongs in a program.
                    throw new ComponentInstallException(
                        ComponentInstallError.UnsafeArchive, $"{entry.Name} ({entry.EntryType})");
            }
        }
    }

    /// <summary>
    /// The full path an entry lands on, or null for an entry that names the
    /// root itself. Anything that would leave the root is an error.
    /// </summary>
    internal static string? ResolveInside(string root, string entryName)
    {
        var name = entryName.Replace('\\', '/');

        if (name.StartsWith('/') || (name.Length >= 2 && name[1] == ':'))
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, entryName);

        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Any(segment => segment == ".."))
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, entryName);

        var kept = segments.Where(segment => segment != ".").ToArray();

        if (kept.Length == 0) return null;

        var full = Path.GetFullPath(Path.Combine(root, string.Join('/', kept)));

        if (!IsInside(root, full))
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, entryName);

        return full;
    }

    private static bool IsInside(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        return path.StartsWith(prefix, comparison);
    }

    /// <summary>
    /// Creates a folder only when no folder above it, inside the root, is a
    /// link: a link made earlier in the same archive must not redirect later entries.
    /// </summary>
    private static void CreateDirectoryInside(string root, string directory)
    {
        RefuseLinkedParents(root, directory);
        Directory.CreateDirectory(directory);
    }

    private static void RefuseLinkedParents(string root, string path)
    {
        var current = Path.GetDirectoryName(path);

        while (current is not null && IsInside(root, current + Path.DirectorySeparatorChar))
        {
            if (Directory.Exists(current) && new DirectoryInfo(current).LinkTarget is not null)
                throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, current);

            current = Path.GetDirectoryName(current);
        }
    }

    private static void WriteFile(
        string root, string target, Stream content, ExtractionBudget budget, CancellationToken ct, UnixFileMode mode)
    {
        RefuseLinkedParents(root, target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        // CreateNew: an entry may not overwrite one written earlier, which is how a link would be swapped for a file.
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int read;

            while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                budget.Spend(read);
                output.Write(buffer, 0, read);
            }
        }

        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, mode);
    }

    private static string ReadSmallText(Stream content, ExtractionBudget budget)
    {
        var buffer = new byte[4096];
        var read = content.Read(buffer, 0, buffer.Length);

        budget.Spend(read);

        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>
    /// A link is kept only when it is relative and, resolved from where it
    /// sits, still lands inside the root.
    /// </summary>
    private static void CreateSymlink(string root, string linkPath, string linkTarget)
    {
        if (OperatingSystem.IsWindows())
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, linkPath);

        var normalised = linkTarget.Replace('\\', '/');

        if (normalised.Length == 0 || normalised.StartsWith('/'))
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, linkTarget);

        var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkPath)!, normalised));

        if (!IsInside(root, resolved))
            throw new ComponentInstallException(ComponentInstallError.UnsafeArchive, linkTarget);

        RefuseLinkedParents(root, linkPath);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.CreateSymbolicLink(linkPath, normalised);
    }

    /// <summary>
    /// The permissions to give a file: what the archive says, without the
    /// set-id and sticky bits, and always readable and writable by its owner.
    /// </summary>
    private static UnixFileMode ModeOf(int archiveMode)
    {
        var permissions = (UnixFileMode)(archiveMode & 0x1FF);

        return archiveMode == 0
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
            : permissions | UnixFileMode.UserRead | UnixFileMode.UserWrite;
    }

    /// <summary>Gives the program its executable bit, whatever the archive recorded.</summary>
    public static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;

        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | ExecutableBits | UnixFileMode.UserRead | UnixFileMode.GroupRead
                                          | UnixFileMode.OtherRead);
    }

    /// <summary>Counts the bytes an extraction may still write.</summary>
    private sealed class ExtractionBudget(long maximumBytes, IProgress<long>? progress)
    {
        private long _declared;
        private long _written;

        /// <summary>Refuses an entry that declares more than the archive may expand to.</summary>
        public void Reserve(long declaredBytes)
        {
            _declared += declaredBytes;

            if (_declared > maximumBytes)
                throw new ComponentInstallException(ComponentInstallError.TooLarge, "The archive expands too far.");
        }

        /// <summary>Counts what was really written, whatever the entry declared.</summary>
        public void Spend(int bytes)
        {
            _written += bytes;

            if (_written > maximumBytes)
                throw new ComponentInstallException(ComponentInstallError.TooLarge, "The archive expands too far.");

            progress?.Report(_written);
        }
    }
}
