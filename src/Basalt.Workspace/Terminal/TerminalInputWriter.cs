namespace Basalt.Workspace.Terminal;

/// <summary>
/// Hands a program its input from a thread of its own, in the order it was given.
///
/// A program that does not read makes the write wait, for as long as it likes. Written by the caller, that wait
/// would stop the interface (keys) or the reader of the program's output (answers to its questions), and with the
/// reader stopped the program could not go on to read either.
/// </summary>
internal sealed class TerminalInputWriter
{
    /// <summary>Room for a large paste. Beyond it input is dropped: nobody has been reading for a long time.</summary>
    internal const int MaximumPendingBytes = 8 * 1024 * 1024;

    private readonly Action<byte[]> _write;
    private readonly Lock _gate = new();
    private readonly Queue<byte[]> _pending = [];
    private Task _writing = Task.CompletedTask;
    private long _pendingBytes;
    private bool _isWriting;
    private bool _stopped;

    /// <param name="write">Writes all the bytes; may block. Called by one thread at a time.</param>
    public TerminalInputWriter(Action<byte[]> write) => _write = write;

    /// <summary>Queues the bytes and returns at once; false when they were dropped.</summary>
    public bool Enqueue(byte[] bytes)
    {
        lock (_gate)
        {
            if (_stopped || _pendingBytes + bytes.Length > MaximumPendingBytes) return false;

            _pending.Enqueue(bytes);
            _pendingBytes += bytes.Length;

            if (_isWriting) return true;

            _isWriting = true;
            _writing = Task.Factory.StartNew(
                WritePending, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            return true;
        }
    }

    /// <summary>Drops what is waiting and gives the write in progress a moment to come back.</summary>
    public void Stop(TimeSpan patience)
    {
        Task writing;

        lock (_gate)
        {
            _stopped = true;
            _pending.Clear();
            _pendingBytes = 0;
            writing = _writing;
        }

        writing.Wait(patience);
    }

    private void Abandon()
    {
        lock (_gate)
        {
            _stopped = true;
            _isWriting = false;
            _pending.Clear();
            _pendingBytes = 0;
        }
    }

    private void WritePending()
    {
        while (true)
        {
            byte[] next;

            lock (_gate)
            {
                if (!_pending.TryDequeue(out next!))
                {
                    _isWriting = false;
                    return;
                }
            }

            try
            {
                _write(next);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // The program is gone: nothing typed from now on can reach it.
                Abandon();
                return;
            }

            lock (_gate) _pendingBytes = Math.Max(0, _pendingBytes - next.Length);
        }
    }
}
