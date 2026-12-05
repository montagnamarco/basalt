using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;

namespace Basalt.Shell.ViewModels;

/// <summary>Persists the latest unsaved revision of one open editor document.</summary>
internal sealed class EditorRecoveryCheckpoint
{
    internal sealed record Revision(string FilePath, string Baseline, string Text,
        bool OpenInDesigner, string? OwningProjectPath, string? LinkedProjectFilePath,
        int OwnerProcessId = 0, DateTime OwnerStartTimeUtc = default);

    internal sealed record Recoverable(string CheckpointPath, Revision Revision, bool DiskMatchesBaseline);

    private static readonly DateTime ProcessStartTimeUtc = ReadCurrentProcessStartTime();

    private string _path;
    private readonly object _gate = new();
    private Revision? _pending;
    private Task? _writer;
    private bool _hasUpdate;
    private bool _closed;
    private bool _writeFailureReported;
    private FileStream? _claim;
    internal Action<Exception?>? ReportWriteState { get; set; }

    internal EditorRecoveryCheckpoint(string directory)
        : this(Path.Combine(directory, $"{Guid.NewGuid():N}.json"), null) { }

    private EditorRecoveryCheckpoint(string path, FileStream? claim)
    {
        _path = path;
        _claim = claim;
    }

    internal static EditorRecoveryCheckpoint? TryClaim(Recoverable candidate)
    {
        if (!File.Exists(candidate.CheckpointPath)) return null;

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        FileStream? claim = null;
        var retired = false;
        try
        {
            // Each published checkpoint keeps one lock identity until the checkpoint is retired.
            claim = new FileStream(candidate.CheckpointPath + ".lock", options);
            using var stream = File.OpenRead(candidate.CheckpointPath);
            var actual = JsonSerializer.Deserialize<Revision>(stream);
            if (actual != candidate.Revision || OwnerIsAlive(candidate.Revision)) return null;

            var checkpoint = new EditorRecoveryCheckpoint(candidate.CheckpointPath, claim);
            claim = null;
            return checkpoint;
        }
        catch (FileNotFoundException) when (claim is not null)
        {
            // The checkpoint was retired between the existence check and acquiring the lock.
            retired = true;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        finally
        {
            claim?.Dispose();
            if (retired) RemoveRetiredLock(candidate.CheckpointPath);
        }
    }

    internal void ReleaseClaim() => Interlocked.Exchange(ref _claim, null)?.Dispose();

    internal static bool TryDiscard(Recoverable candidate)
    {
        var checkpoint = TryClaim(candidate);
        if (checkpoint is null) return false;

        try
        {
            checkpoint.Retire();
            return true;
        }
        finally
        {
            checkpoint.ReleaseClaim();
        }
    }

    internal static IReadOnlyList<Recoverable> FindRecoverable(string directory)
    {
        if (!Directory.Exists(directory)) return [];

        var candidates = new List<Recoverable>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;

            try
            {
                using var stream = File.OpenRead(path);
                var revision = JsonSerializer.Deserialize<Revision>(stream);
                if (revision is not { Baseline: not null, Text: not null, FilePath.Length: > 0 }
                    || !Path.IsPathFullyQualified(revision.FilePath)
                    || OwnerIsAlive(revision))
                    continue;

                var diskText = TryReadDiskText(revision.FilePath);
                // A process can stop after publication but before it retires the checkpoint.
                // Keep the checkpoint in case the source changes after this scan.
                if (string.Equals(diskText, revision.Text, StringComparison.Ordinal)) continue;

                var matchesBaseline = string.Equals(diskText, revision.Baseline, StringComparison.Ordinal);
                candidates.Add(new Recoverable(path, revision, matchesBaseline));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                Trace.TraceWarning("Could not read editor recovery checkpoint: {0}", exception.Message);
            }
        }

        return candidates;
    }

    private static string? TryReadDiskText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static DateTime ReadCurrentProcessStartTime()
    {
        using var owner = Process.GetCurrentProcess();
        return owner.StartTime.ToUniversalTime();
    }

    private static bool OwnerIsAlive(Revision revision)
    {
        if (revision.OwnerProcessId <= 0) return false;
        if (revision.OwnerProcessId == Environment.ProcessId)
            return revision.OwnerStartTimeUtc == ProcessStartTimeUtc;

        try
        {
            using var owner = Process.GetProcessById(revision.OwnerProcessId);
            return !owner.HasExited && owner.StartTime.ToUniversalTime() == revision.OwnerStartTimeUtc;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // A live process may be inaccessible to this instance.
            return true;
        }
    }

    internal Task Update(Func<Revision?> capture)
    {
        lock (_gate)
        {
            if (_closed) return _writer ?? Task.CompletedTask;
            _pending = capture();
            _hasUpdate = true;
            return _writer ??= Task.Run(WritePendingAsync);
        }
    }

    internal Task PendingWrite
    {
        get
        {
            lock (_gate)
                return _writer ?? Task.CompletedTask;
        }
    }

    internal Task CloseAsync()
    {
        lock (_gate)
        {
            var removal = Update(() => null);
            _closed = true;
            return removal;
        }
    }

    private async Task WritePendingAsync()
    {
        // Batch keystrokes while still checkpointing periodically during continuous typing.
        await Task.Delay(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
        while (true)
        {
            Revision? revision;
            lock (_gate)
            {
                if (!_hasUpdate)
                {
                    _writer = null;
                    return;
                }

                revision = _pending;
                _pending = null;
                _hasUpdate = false;
            }

            try
            {
                Write(revision);
                if (revision is not null && _writeFailureReported)
                {
                    _writeFailureReported = false;
                    ReportWriteState?.Invoke(null);
                }
            }
            catch (DirectoryNotFoundException) when (revision is null)
            {
                // There is nothing to remove if this document never needed a checkpoint.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not update editor recovery checkpoint: {0}", exception.Message);
                if (revision is not null && !_writeFailureReported)
                {
                    _writeFailureReported = true;
                    ReportWriteState?.Invoke(exception);
                }
            }
            finally
            {
                if (revision is null) ReleaseClaim();
            }
        }
    }

    private void Write(Revision? revision)
    {
        if (revision is null)
        {
            Retire();
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var staged = false;
        try
        {
            using (var stream = new FileStream(temporaryPath, options))
            {
                staged = true;
                var ownedRevision = revision with
                {
                    OwnerProcessId = Environment.ProcessId,
                    OwnerStartTimeUtc = ProcessStartTimeUtc,
                };
                JsonSerializer.Serialize(stream, ownedRevision);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _path, overwrite: true);
            staged = false;
        }
        finally
        {
            if (staged) File.Delete(temporaryPath);
        }
    }

    private void Retire()
    {
        var retiredPath = _path;
        File.Delete(retiredPath);

        // A waiter may still have the old lock open. Never publish to its checkpoint path again.
        _path = Path.Combine(Path.GetDirectoryName(retiredPath)!, $"{Guid.NewGuid():N}.json");
        ReleaseClaim();
        RemoveRetiredLock(retiredPath);
    }

    private static void RemoveRetiredLock(string retiredPath)
    {
        try
        {
            File.Delete(retiredPath + ".lock");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not remove retired editor recovery lock: {0}", exception.Message);
        }
    }
}
