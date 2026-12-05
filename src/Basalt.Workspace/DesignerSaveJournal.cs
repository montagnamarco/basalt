using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Basalt.Workspace;

/// <summary>Records the location of designer backups before their replacements reach disk.</summary>
internal sealed class DesignerSaveJournal(string directory)
{
    internal sealed record Backup(string Destination, string? BackupPath,
        string? OriginalDigest = null, string? PublishedDigest = null, string? CreationStagePath = null,
        string? ReplacementStagePath = null);

    internal sealed record Group(string JournalPath, IReadOnlyList<Backup> Backups, bool IsComplete)
    {
        internal bool CanRestore => IsComplete &&
            Backups.All(backup => backup.PublishedDigest is not null
                && (backup.BackupPath is null
                    ? backup.OriginalDigest is null && backup.CreationStagePath is not null
                    : backup.OriginalDigest is not null));
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private const string SearchPattern = "*.designer-save.jsonl";
    private const string PublishedRecord = "\"published\"";
    private readonly string _path = Path.Combine(directory, $"{Guid.NewGuid():N}.designer-save.jsonl");
    private FileStream? _writer;

    internal void Record(Backup backup)
    {
        // The caller must be able to roll back before replacing any file whose backup cannot be found after a crash.
        _writer ??= OpenWriter();
        WriteRecord(JsonSerializer.Serialize(backup));
    }

    internal void MarkPublished()
    {
        if (_writer is null) return;

        try { WriteRecord(PublishedRecord); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not mark the designer save as published: {0}", exception.Message);
        }
    }

    private void WriteRecord(string record)
    {
        _writer!.Write(Encoding.UTF8.GetBytes(record + "\n"));
        _writer.Flush(flushToDisk: true);
    }

    private FileStream OpenWriter()
    {
        Directory.CreateDirectory(directory);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        return new FileStream(_path, options);
    }

    internal void Close(bool keep)
    {
        if (_writer is null) return;

        try
        {
            _writer.Dispose();
            if (!keep) File.Delete(_path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not close the designer save journal: {0}", exception.Message);
        }
    }

    internal static IReadOnlyList<Backup> FindBackups(string directory) =>
        FindGroups(directory).SelectMany(group => group.Backups)
            .Where(backup => File.Exists(backup.BackupPath)).ToArray();

    private static string[] FindJournals(string directory)
    {
        if (!Directory.Exists(directory)) return [];

        try { return Directory.GetFiles(directory, SearchPattern); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<Group> FindGroups(string directory)
    {
        var groups = new List<Group>();
        foreach (var journal in FindJournals(directory))
        {
            try
            {
                // A live save holds this file exclusively. A crashed process releases the handle.
                using var stream = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None);
                var backups = ReadBackups(stream, out var complete, out var published);
                if (!published && backups.Any(HasRecoveryArtifact))
                    groups.Add(new Group(journal, backups, complete));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The writer may still be running or may have removed the completed journal.
            }
        }
        return groups;
    }

    internal static void CleanPublishedBackups(string directory)
    {
        foreach (var journal in FindJournals(directory))
        {
            try
            {
                if (TryCleanPublishedJournal(journal))
                    File.Delete(journal);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException)
            {
                Trace.TraceWarning("Could not clean a completed designer save: {0}", exception.Message);
            }
        }
    }

    private static bool TryCleanPublishedJournal(string journal)
    {
        using var stream = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None);
        var backups = ReadBackups(stream, out var complete, out var published);
        if (!published || !new Group(journal, backups, complete).CanRestore || !HasDistinctPaths(backups))
            return false;

        var destinations = backups.Select(backup => backup.Destination).ToHashSet(PathIdentity.Comparer);
        var cleaned = false;
        FilePublicationLock.RunBatch(destinations, () =>
        {
            if (!backups.All(backup => CanCleanBackup(backup, destinations))) return;

            cleaned = backups.All(ReleasePublishedBackup);
        });
        return cleaned;
    }

    private static bool CanCleanBackup(Backup backup, HashSet<string> destinations)
    {
        if (!Path.IsPathFullyQualified(backup.Destination)
            || !PathIdentity.Comparer.Equals(PathIdentity.Canonical(backup.Destination), backup.Destination)
            || !HasDigest(backup.Destination, backup.PublishedDigest)) return false;

        if (backup.BackupPath is not { } path)
        {
            var stage = backup.CreationStagePath!;
            return IsAdjacentArtifact(backup.Destination, stage, ".stage") && !Path.Exists(stage);
        }

        var retired = path + ".retired";
        return !destinations.Contains(path) && !destinations.Contains(retired)
            && IsAdjacentArtifact(backup.Destination, path, ".bak")
            && (backup.ReplacementStagePath is not { } replacementStage
                || (IsAdjacentArtifact(backup.Destination, replacementStage, ".stage") && !Path.Exists(replacementStage)))
            && PathIdentity.Comparer.Equals(PathIdentity.Canonical(retired), retired)
            && (!Path.Exists(path) || HasDigest(path, backup.OriginalDigest))
            && (!Path.Exists(retired) || (!Path.Exists(path) && HasDigest(retired, backup.OriginalDigest)));
    }

    private static bool ReleasePublishedBackup(Backup backup)
    {
        if (backup.BackupPath is not { } path) return true;

        // Moving first lets a later startup resume cleanup and keeps any bytes that raced the checks.
        var retired = path + ".retired";
        if (File.Exists(path)) File.Move(path, retired);
        if (!Path.Exists(retired)) return true;
        if (!HasDigest(retired, backup.OriginalDigest)) return false;

        File.Delete(retired);
        return true;
    }

    private static bool HasDigest(string path, string? digest) =>
        File.Exists(path) && Digest(File.ReadAllBytes(path)) == digest;

    internal static bool Restore(Group group)
    {
        if (!group.CanRestore) return false;

        using (var stream = new FileStream(group.JournalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var backups = ReadBackups(stream, out var complete, out var markedPublished);
            if (markedPublished || !complete || !backups.SequenceEqual(group.Backups))
                return false;

            var paths = GroupPaths(backups).ToArray();
            if (paths.Distinct(PathIdentity.Comparer).Count() != paths.Length || !paths.All(IsCanonicalPath))
                return false;

            if (!WinFormsResourcePublication.TryPublishRecovery(paths, () => PlanRestore(backups)))
                return false;
        }

        try { File.Delete(group.JournalPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not remove the restored designer save journal: {0}", exception.Message);
        }
        return true;
    }

    private static WinFormsResourcePublication.Output[]? PlanRestore(IReadOnlyList<Backup> backups)
    {
        var outputs = new List<WinFormsResourcePublication.Output>();
        foreach (var backup in backups)
        {
            if (!IsCanonicalPath(backup.Destination)) return null;
            if (backup.BackupPath is null)
            {
                if (!PlanCreatedFileRestore(backup, outputs)) return null;
                continue;
            }

            if (!IsAdjacentArtifact(backup.Destination, backup.BackupPath, ".bak")) return null;

            var published = File.ReadAllBytes(backup.Destination);
            var publishedDigest = Digest(published);
            if (!PlanReplacementStageRestore(backup, publishedDigest, outputs)) return null;
            if (publishedDigest == backup.OriginalDigest) continue;
            if (publishedDigest != backup.PublishedDigest || !File.Exists(backup.BackupPath)) return null;

            var original = File.ReadAllBytes(backup.BackupPath);
            if (Digest(original) != backup.OriginalDigest) return null;

            outputs.Add(new WinFormsResourcePublication.Output(backup.Destination, published, original));
        }

        return outputs.ToArray();
    }

    private static bool IsCanonicalPath(string path) =>
        Path.IsPathFullyQualified(path) && PathIdentity.Comparer.Equals(PathIdentity.Canonical(path), path);

    private static IEnumerable<string> GroupPaths(IEnumerable<Backup> backups) => backups
        .SelectMany(backup => new[] { backup.Destination, backup.BackupPath, backup.CreationStagePath,
            backup.ReplacementStagePath })
        .OfType<string>();

    private static bool HasDistinctPaths(IEnumerable<Backup> backups)
    {
        var paths = GroupPaths(backups).ToArray();
        return paths.Distinct(PathIdentity.Comparer).Count() == paths.Length;
    }

    private static bool PlanReplacementStageRestore(Backup backup, string currentDigest,
        List<WinFormsResourcePublication.Output> outputs)
    {
        if (backup.ReplacementStagePath is not { } stage) return true;
        if (!IsAdjacentArtifact(backup.Destination, stage, ".stage") || Directory.Exists(stage)) return false;
        if (!File.Exists(stage)) return true;

        if (currentDigest != backup.OriginalDigest || Path.Exists(backup.BackupPath)) return false;

        var bytes = File.ReadAllBytes(stage);
        if (Digest(bytes) != backup.PublishedDigest) return false;

        outputs.Add(new WinFormsResourcePublication.Output(stage, bytes, null));
        return true;
    }

    private static bool PlanCreatedFileRestore(Backup backup, List<WinFormsResourcePublication.Output> outputs)
    {
        if (backup.CreationStagePath is not { } stage ||
            !IsAdjacentArtifact(backup.Destination, stage, ".stage")) return false;

        if (Directory.Exists(backup.Destination) || Directory.Exists(stage)) return false;

        var destinationExists = File.Exists(backup.Destination);
        var stageExists = File.Exists(stage);
        if (destinationExists && stageExists) return false;
        if (!destinationExists && !stageExists) return true;

        var path = destinationExists ? backup.Destination : stage;
        var bytes = File.ReadAllBytes(path);
        if (Digest(bytes) != backup.PublishedDigest) return false;

        outputs.Add(new WinFormsResourcePublication.Output(path, bytes, null));
        return true;
    }

    private static bool HasRecoveryArtifact(Backup backup) => backup.BackupPath is { } path
        ? File.Exists(path) || Path.Exists(backup.ReplacementStagePath)
        : File.Exists(backup.Destination) || Directory.Exists(backup.Destination) || Path.Exists(backup.CreationStagePath);

    private static bool IsAdjacentArtifact(string destination, string artifact, string extension)
    {
        if (!Path.IsPathFullyQualified(artifact)) return false;

        const string prefix = ".basalt-resource-";
        var name = Path.GetFileNameWithoutExtension(artifact);
        return name.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[prefix.Length..], "N", out _)
            && Path.GetExtension(artifact) == extension
            && PathIdentity.Comparer.Equals(Path.GetDirectoryName(destination), Path.GetDirectoryName(artifact))
            && PathIdentity.Comparer.Equals(PathIdentity.Canonical(artifact), artifact);
    }

    private static List<Backup> ReadBackups(Stream stream, out bool complete, out bool published)
    {
        var endsWithNewline = true;
        if (stream.Length != 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            endsWithNewline = stream.ReadByte() == '\n';
            stream.Seek(0, SeekOrigin.Begin);
        }

        using var reader = new StreamReader(stream, leaveOpen: true);
        var backups = new List<Backup>();
        // An interrupted record can contain valid JSON before its final newline reaches disk.
        complete = endsWithNewline;
        published = false;
        while (reader.ReadLine() is { } line)
        {
            if (line == PublishedRecord)
            {
                var atEnd = reader.EndOfStream;
                published = !atEnd || endsWithNewline;
                // A completed save has a single terminal marker. Keep its artifacts if the journal is inconsistent.
                complete &= atEnd;
                break;
            }

            if (ReadBackup(line) is { } backup)
                backups.Add(backup);
            else
                complete = false;
        }
        return backups;
    }

    private static Backup? ReadBackup(string line)
    {
        try
        {
            var backup = JsonSerializer.Deserialize<Backup>(line);
            return backup is { Destination.Length: > 0 } && backup.BackupPath != string.Empty ? backup : null;
        }
        catch (JsonException)
        {
            // A crash can interrupt the last record. Earlier flushed records still apply.
            return null;
        }
    }
}
