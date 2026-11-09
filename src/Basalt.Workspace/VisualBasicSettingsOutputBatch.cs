using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Basalt.Workspace;

/// <summary>The outcome of publishing generated settings outputs.</summary>
public enum SettingsOutputBatchStatus
{
    Published,
    NoChanges,
    Refused,
    RolledBack,
    PartialFailure
}

/// <summary>Reports whether a batch was published, reverted, or needs manual inspection.</summary>
public sealed record SettingsOutputBatchResult(SettingsOutputBatchStatus Status, ImmutableArray<string> UncertainPaths);

/// <summary>Signals that a single-output publication could not be safely reverted.</summary>
public sealed class SettingsOutputPartialFailureException(ImmutableArray<string> uncertainPaths)
    : InvalidOperationException("A generated settings output may have changed and could not be safely restored.")
{
    /// <summary>Files whose final state requires inspection.</summary>
    public ImmutableArray<string> UncertainPaths { get; } = uncertainPaths;
}

/// <summary>Stages and publishes existing generated settings outputs as a best-effort batch.</summary>
public static class VisualBasicSettingsOutputBatch
{
    /// <summary>
    /// Publishes prepared outputs after snapshot checks. A failed move is followed by guarded rollback;
    /// separate processes can still race the checks and moves. Changed outputs are refused on Windows
    /// until destination access control and replacement-failure behavior can be preserved safely.
    /// </summary>
    public static Task<SettingsOutputBatchResult> PublishAsync(
        IReadOnlyList<VisualBasicSettingsOutput> outputs,
        Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken = default,
        Func<Action, CancellationToken, Task<bool>>? commit = null,
        Func<Action, Task<bool>>? rollbackCommit = null) =>
        PublishForTestsAsync(outputs, stillCurrent, cancellationToken, commit, rollbackCommit, null);

    internal static Task<SettingsOutputBatchResult> PublishForTestsAsync(
        IReadOnlyList<VisualBasicSettingsOutput> outputs,
        Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken,
        Func<Action, CancellationToken, Task<bool>>? commit,
        Func<Action, Task<bool>>? rollbackCommit,
        Action<int, Action>? move,
        Func<string, string>? stageDirectory = null) => Task.Run(
            () => PublishCoreAsync(outputs, stillCurrent, cancellationToken, commit, rollbackCommit, move, stageDirectory),
            cancellationToken);

    private static async Task<SettingsOutputBatchResult> PublishCoreAsync(
        IReadOnlyList<VisualBasicSettingsOutput> outputs,
        Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken,
        Func<Action, CancellationToken, Task<bool>>? commit,
        Func<Action, Task<bool>>? rollbackCommit,
        Action<int, Action>? move,
        Func<string, string>? stageDirectory)
    {
        if (commit is not null && rollbackCommit is null)
            throw new ArgumentException("A UI-checked rollback callback is required when a commit callback is supplied.");
        var entries = outputs.ToArray();
        if (OperatingSystem.IsWindows() && entries.Any(entry => entry.Changed))
            return Result(SettingsOutputBatchStatus.Refused);
        if (entries.Select(entry => entry.CanonicalPath).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            return Result(SettingsOutputBatchStatus.Refused);

        var staged = new List<StagedOutput>();
        try
        {
            if (!await ValidateAsync(entries, stillCurrent, cancellationToken).ConfigureAwait(false))
                return Result(SettingsOutputBatchStatus.Refused);
            foreach (var entry in entries.Where(entry => entry.Changed))
            {
                if (IsReadOnly(entry)) return Result(SettingsOutputBatchStatus.Refused);
                var stage = await StagedOutput.CreateAsync(entry, cancellationToken, stageDirectory).ConfigureAwait(false);
                staged.Add(stage);
            }

            if (!await ValidateAsync(entries, stillCurrent, cancellationToken).ConfigureAwait(false))
                return Result(SettingsOutputBatchStatus.Refused);
            cancellationToken.ThrowIfCancellationRequested();
            if (staged.Count == 0)
                return Result(SettingsOutputBatchStatus.NoChanges);
            return await CommitAsync(staged, cancellationToken, commit, rollbackCommit, move).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return Result(SettingsOutputBatchStatus.Refused);
        }
        finally
        {
            foreach (var stage in staged)
                stage.Cleanup();
        }
    }

    private static async Task<SettingsOutputBatchResult> CommitAsync(
        List<StagedOutput> staged,
        CancellationToken cancellationToken,
        Func<Action, CancellationToken, Task<bool>>? commit,
        Func<Action, Task<bool>>? rollbackCommit,
        Action<int, Action>? move)
    {
        var attempted = new List<StagedOutput>();
        var started = false;
        var completed = false;
        Exception? failure = null;
        void Publish()
        {
            if (started) throw new InvalidOperationException("The commit callback invoked publication twice.");
            started = true;
            try
            {
                for (var index = 0; index < staged.Count; index++)
                {
                    var stage = staged[index];
                    attempted.Add(stage);
                    void Move() => File.Move(stage.UpdatedPath, stage.Entry.CanonicalPath, overwrite: true);
                    if (move is null) Move();
                    else move(index, Move);
                }
                completed = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure = exception;
            }
        }

        var accepted = false;
        try
        {
            if (commit is null)
            {
                Publish();
                accepted = true;
            }
            else
            {
                accepted = await commit(Publish, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!started && cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
        }

        if (!started)
            return Result(SettingsOutputBatchStatus.Refused);
        if (accepted && completed && failure is null)
            return Result(SettingsOutputBatchStatus.Published);
        return await RollbackAsync(attempted, rollbackCommit).ConfigureAwait(false);
    }

    private static async Task<SettingsOutputBatchResult> RollbackAsync(
        List<StagedOutput> attempted, Func<Action, Task<bool>>? rollbackCommit)
    {
        var uncertain = ImmutableArray.CreateBuilder<string>();
        foreach (var stage in attempted.AsEnumerable().Reverse())
        {
            try
            {
                var state = await ObserveAsync(stage.Entry, CancellationToken.None).ConfigureAwait(false);
                if (state is null)
                {
                    uncertain.Add(stage.Entry.Path);
                    continue;
                }
                if (state.AsSpan().SequenceEqual(stage.Entry.Original))
                    continue;
                if (!state.AsSpan().SequenceEqual(stage.Entry.Updated))
                {
                    uncertain.Add(stage.Entry.Path);
                    continue;
                }

                var restored = false;
                void Restore()
                {
                    if (restored) throw new InvalidOperationException("The rollback callback invoked restoration twice.");
                    File.Move(stage.BackupPath, stage.Entry.CanonicalPath, overwrite: true);
                    restored = true;
                }
                if (rollbackCommit is null)
                    Restore();
                else if (!await rollbackCommit(Restore).ConfigureAwait(false) || !restored)
                    uncertain.Add(stage.Entry.Path);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                try
                {
                    var current = await ObserveAsync(stage.Entry, CancellationToken.None).ConfigureAwait(false);
                    if (current is not null && current.AsSpan().SequenceEqual(stage.Entry.Original))
                        continue;
                }
                catch (Exception observationError) when (observationError is not OutOfMemoryException)
                {
                }
                uncertain.Add(stage.Entry.Path);
            }
        }
        return uncertain.Count == 0
            ? Result(SettingsOutputBatchStatus.RolledBack)
            : new SettingsOutputBatchResult(SettingsOutputBatchStatus.PartialFailure, uncertain.ToImmutable());
    }

    private static async Task<bool> ValidateAsync(
        VisualBasicSettingsOutput[] entries, Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken cancellationToken)
    {
        if (!await stillCurrent(cancellationToken).ConfigureAwait(false)) return false;
        foreach (var entry in entries)
        {
            var bytes = await ObserveAsync(entry, cancellationToken).ConfigureAwait(false);
            if (bytes is null || !bytes.AsSpan().SequenceEqual(entry.Original)) return false;
        }
        return true;
    }

    private static async Task<byte[]?> ObserveAsync(VisualBasicSettingsOutput entry, CancellationToken cancellationToken)
    {
        if (!string.Equals(PathIdentity.Canonical(entry.Path), entry.CanonicalPath, StringComparison.Ordinal))
            return null;
        var attributes = File.GetAttributes(entry.CanonicalPath);
        if ((attributes & FileAttributes.ReadOnly) != (entry.Attributes & FileAttributes.ReadOnly))
            return null;
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(entry.CanonicalPath) != entry.Mode)
            return null;
        return await File.ReadAllBytesAsync(entry.CanonicalPath, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsReadOnly(VisualBasicSettingsOutput entry)
    {
        if ((entry.Attributes & FileAttributes.ReadOnly) != 0) return true;
        const UnixFileMode writeBits = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        return entry.Mode is { } mode && (mode & writeBits) == 0;
    }

    private static SettingsOutputBatchResult Result(SettingsOutputBatchStatus status) => new(status, []);

    private sealed class StagedOutput(VisualBasicSettingsOutput entry, string directory, string updatedPath, string backupPath)
    {
        private bool _updatedCreated;
        private bool _backupCreated;
        internal VisualBasicSettingsOutput Entry => entry;
        internal string UpdatedPath => updatedPath;
        internal string BackupPath => backupPath;

        internal static async Task<StagedOutput> CreateAsync(VisualBasicSettingsOutput entry, CancellationToken cancellationToken,
            Func<string, string>? stageDirectory)
        {
            var parent = Path.GetDirectoryName(entry.CanonicalPath)!;
            var directory = stageDirectory is null
                ? Path.Combine(parent, ".basalt-settings-" + Guid.NewGuid().ToString("N"))
                : stageDirectory(parent);
            CreatePrivateDirectory(directory);
            var stage = new StagedOutput(entry, directory, Path.Combine(directory, "updated"), Path.Combine(directory, "original"));
            try
            {
                await using (var updated = new FileStream(stage.UpdatedPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, useAsync: true))
                {
                    stage._updatedCreated = true;
                    await updated.WriteAsync(entry.Updated, cancellationToken).ConfigureAwait(false);
                }
                await using (var backup = new FileStream(stage.BackupPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, useAsync: true))
                {
                    stage._backupCreated = true;
                    await backup.WriteAsync(entry.Original, cancellationToken).ConfigureAwait(false);
                }
                if (!OperatingSystem.IsWindows() && entry.Mode is { } mode)
                {
                    File.SetUnixFileMode(stage.UpdatedPath, mode);
                    File.SetUnixFileMode(stage.BackupPath, mode);
                }
                return stage;
            }
            catch
            {
                stage.Cleanup();
                throw;
            }
        }

        private static void CreatePrivateDirectory(string directory)
        {
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Settings output publication is unavailable on Windows.");
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (CreateUnixDirectory(directory, (uint)privateMode) != 0)
                throw new IOException("The staging directory could not be created exclusively.");
            try
            {
                if (new DirectoryInfo(directory).LinkTarget is not null || File.GetUnixFileMode(directory) != privateMode)
                    throw new IOException("The staging directory is not private.");
            }
            catch
            {
                Directory.Delete(directory);
                throw;
            }
        }

        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        private static extern int CreateUnixDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

        internal void Cleanup()
        {
            try
            {
                if (_updatedCreated && File.Exists(updatedPath)) File.Delete(updatedPath);
                if (_backupCreated && File.Exists(backupPath)) File.Delete(backupPath);
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
