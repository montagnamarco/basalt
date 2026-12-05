namespace Basalt.Workspace;

/// <summary>Stages a resource import and reverts files already published if a later write fails.</summary>
internal static class WinFormsResourcePublication
{
    private static readonly object PublicationLock = new();

    internal sealed record Output(string Path, byte[]? OriginalBytes, byte[]? UpdatedBytes);

    private sealed class StagedOutput(Output output)
    {
        private readonly string _stagingPrefix = Path.Combine(Path.GetDirectoryName(output.Path)!,
            $".basalt-resource-{Guid.NewGuid():N}");

        internal string PathOnDisk => output.Path;
        internal string BackupPath => _stagingPrefix + ".bak";
        internal string RecoveryPath => _stagingPrefix + ".recovery";
        private string StagedPath => _stagingPrefix + ".stage";
        internal bool Published { get; private set; }

        internal void CheckDestination()
        {
            if (output.OriginalBytes is null)
            {
                if (!File.Exists(output.Path) && !Directory.Exists(output.Path)) return;
            }
            else if (File.ReadAllBytes(output.Path).AsSpan().SequenceEqual(output.OriginalBytes))
            {
                return;
            }

            throw DestinationChanged();
        }

        private IOException DestinationChanged() => new($"The resource destination changed during import: {output.Path}");

        internal void Stage(List<string> createdDirectories, DesignerSaveJournal? journal)
        {
            EnsureImportDirectory(Path.GetDirectoryName(output.Path)!, createdDirectories);
            if (output.OriginalBytes is not null)
                CheckWritable();
            if (output.UpdatedBytes is null) return;

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (output.OriginalBytes is not null && !OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using var stream = new FileStream(StagedPath, options);
            stream.Write(output.UpdatedBytes);
            stream.Flush(flushToDisk: true);

            if (journal is null) return;

            var preparedDigest = DesignerSaveJournal.Digest(output.UpdatedBytes);
            if (output.OriginalBytes is null)
                journal.Record(new DesignerSaveJournal.Backup(output.Path, null,
                    PublishedDigest: preparedDigest, CreationStagePath: StagedPath));
            else
                journal.Record(new DesignerSaveJournal.Backup(output.Path, BackupPath,
                    DesignerSaveJournal.Digest(output.OriginalBytes), preparedDigest, ReplacementStagePath: StagedPath));
        }

        internal void Publish(Action<string>? beforeReplace)
        {
            if (output.UpdatedBytes is null)
            {
                beforeReplace?.Invoke(output.Path);
                CheckWritable();
                CheckDestination();
                File.Move(output.Path, BackupPath);
                Published = true;
                CheckDisplacedBytes();
                return;
            }

            if (output.OriginalBytes is null)
            {
                File.Move(StagedPath, output.Path);
                Published = true;
                return;
            }

            beforeReplace?.Invoke(output.Path);
            CheckWritable();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(StagedPath, File.GetUnixFileMode(output.Path));

            CheckDestination();
            File.Replace(StagedPath, output.Path, BackupPath);
            Published = true;
            CheckDisplacedBytes();
        }

        private void CheckDisplacedBytes()
        {
            // The backup contains what the replacement actually displaced, including an edit after validation.
            if (!File.ReadAllBytes(BackupPath).AsSpan().SequenceEqual(output.OriginalBytes))
                throw DestinationChanged();
        }

        private void CheckWritable()
        {
            if ((File.GetAttributes(output.Path) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException(output.Path);

            // A directory can grant replacement rights even when the file denies writes.
            using var access = new FileStream(output.Path, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
        }

        internal void RollBack(Action<string>? beforeRollback)
        {
            beforeRollback?.Invoke(output.Path);
            if (output.UpdatedBytes is null)
            {
                // A failed recovery must restore the removed file without replacing a new external file.
                File.Move(BackupPath, output.Path);
                Published = false;
                return;
            }

            CheckWritable();

            // Check after inspecting permissions so a late edit can stay at its original path.
            if (!File.ReadAllBytes(output.Path).AsSpan().SequenceEqual(output.UpdatedBytes))
                throw new IOException($"The resource destination changed during rollback: {output.Path}");

            if (output.OriginalBytes is null)
                File.Move(output.Path, RecoveryPath);
            else
                File.Replace(BackupPath, output.Path, RecoveryPath);
            Published = false;

            // Keep the displaced bytes if another writer changed the file after the rollback check.
            if (!File.ReadAllBytes(RecoveryPath).AsSpan().SequenceEqual(output.UpdatedBytes))
                throw new IOException($"The resource destination changed during rollback: {output.Path}");

            TryDelete(RecoveryPath);
        }

        internal void CleanUp(bool preserveBackup)
        {
            TryDelete(StagedPath);
            if (preserveBackup) return;

            TryDelete(BackupPath);
            TryDelete(RecoveryPath);
        }
    }

    internal static void Publish(IReadOnlyList<Output> outputs, Action<string>? beforeReplace = null,
        Action<string>? beforeRollback = null, string? recoveryDirectory = null)
    {
        lock (PublicationLock)
            PublishCore(outputs, beforeReplace, beforeRollback, recoveryDirectory);
    }

    internal static bool TryPublishRecovery(string[] canonicalPaths, Func<Output[]?> planRecovery)
    {
        var restored = false;
        lock (PublicationLock)
        {
            // Entries requiring no write must still match the journal when the group is published.
            FilePublicationLock.RunBatch(canonicalPaths, () =>
            {
                var outputs = planRecovery();
                if (outputs is null) return;

                PublishLocked(outputs, beforeReplace: null, beforeRollback: null, recoveryDirectory: null);
                restored = true;
            });
        }

        return restored;
    }

    private static void PublishCore(IReadOnlyList<Output> outputs, Action<string>? beforeReplace,
        Action<string>? beforeRollback, string? recoveryDirectory)
    {
        var destinations = outputs.Select(ResolveDestination).ToArray();
        if (destinations.Any(output => output.OriginalBytes is null && output.UpdatedBytes is null))
            throw new IOException("A missing resource destination cannot be removed.");

        if (destinations.Select(output => output.Path).Distinct(PathIdentity.Comparer).Count() != destinations.Length)
            throw new IOException("Multiple resource outputs resolve to the same file.");

        FilePublicationLock.RunBatch(destinations.Select(output => output.Path),
            () => PublishLocked(destinations, beforeReplace, beforeRollback, recoveryDirectory));
    }

    private static void PublishLocked(Output[] destinations, Action<string>? beforeReplace,
        Action<string>? beforeRollback, string? recoveryDirectory)
    {
        var staged = destinations.Select(output => new StagedOutput(output)).ToArray();
        var createdDirectories = new List<string>();
        var completed = false;
        var preserveBackups = false;
        var journal = recoveryDirectory is null ? null : new DesignerSaveJournal(recoveryDirectory);
        try
        {
            // Detect stale inputs before staging or replacing any member of the group.
            foreach (var output in staged)
                output.CheckDestination();

            foreach (var output in staged)
                output.Stage(createdDirectories, journal);
            foreach (var output in staged)
                output.Publish(beforeReplace);
            journal?.MarkPublished();
            completed = true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            var recovery = RollBack(staged, beforeRollback);

            if (recovery.Count == 0) throw;

            preserveBackups = true;
            throw new IOException($"The resource import requires recovery: {string.Join(", ", recovery)}", failure);
        }
        finally
        {
            foreach (var output in staged)
                output.CleanUp(preserveBackups);
            journal?.Close(keep: staged.Any(output => File.Exists(output.BackupPath)));

            if (!completed)
            {
                for (var index = createdDirectories.Count - 1; index >= 0; index--)
                    TryDeleteImportDirectory(createdDirectories[index]);
            }
        }
    }

    // Editor saves may discover a replacement tab after each publication.
    internal sealed class SaveSession(string? recoveryDirectory = null) : IDisposable
    {
        private readonly List<StagedOutput> _staged = [];
        private readonly List<string> _createdDirectories = [];
        private readonly DesignerSaveJournal? _journal = recoveryDirectory is null
            ? null
            : new DesignerSaveJournal(recoveryDirectory);
        private bool _preserveBackups;
        private bool _reverted;

        internal void Publish(Output output)
        {
            lock (PublicationLock)
            {
                var stage = new StagedOutput(ResolveDestination(output));
                _staged.Add(stage);
                stage.Stage(_createdDirectories, _journal);
                FilePublicationLock.Run(stage.PathOnDisk, () => stage.Publish(beforeReplace: null));
            }
        }

        internal void Revert()
        {
            lock (PublicationLock)
            {
                _reverted = true;
                var recovery = RollBack(_staged, beforeRollback: null);
                _preserveBackups = recovery.Count != 0;
                if (_preserveBackups)
                    throw new IOException(string.Join(Environment.NewLine, recovery));
            }
        }

        internal void CompletePublication() => _journal?.MarkPublished();

        public void Dispose()
        {
            foreach (var stage in _staged)
                stage.CleanUp(_preserveBackups);
            _journal?.Close(keep: _staged.Any(stage => File.Exists(stage.BackupPath)));
            if (!_reverted) return;

            for (var index = _createdDirectories.Count - 1; index >= 0; index--)
                TryDeleteImportDirectory(_createdDirectories[index]);
        }
    }

    private static List<string> RollBack(IEnumerable<StagedOutput> staged, Action<string>? beforeRollback)
    {
        var recovery = new List<string>();
        foreach (var output in staged.Reverse())
        {
            if (!output.Published)
            {
                if (File.Exists(output.BackupPath))
                    recovery.Add($"{output.PathOnDisk} ({output.BackupPath})");
                continue;
            }

            try
            {
                FilePublicationLock.Run(output.PathOnDisk, () => output.RollBack(beforeRollback));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                var copies = new[] { output.BackupPath, output.RecoveryPath }.Where(File.Exists).ToArray();
                recovery.Add(copies.Length == 0
                    ? output.PathOnDisk
                    : $"{output.PathOnDisk} ({string.Join(", ", copies)})");
            }
        }
        return recovery;
    }

    private static void EnsureImportDirectory(string directory, List<string> createdDirectories)
    {
        if (Directory.Exists(directory)) return;

        if (Path.GetDirectoryName(directory) is { } parent)
            EnsureImportDirectory(parent, createdDirectories);

        Directory.CreateDirectory(directory);
        createdDirectories.Add(directory);
    }

    private static void TryDeleteImportDirectory(string directory)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(directory, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static Output ResolveDestination(Output output)
    {
        var fullPath = Path.GetFullPath(output.Path);
        var destination = output.OriginalBytes is null
            ? Path.Combine(PathIdentity.Canonical(Path.GetDirectoryName(fullPath)!), Path.GetFileName(fullPath))
            : PathIdentity.Canonical(fullPath);
        return output with { Path = destination };
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
