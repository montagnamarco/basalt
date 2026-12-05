using System.Security.Cryptography;
using System.Text;

namespace Basalt.Workspace;

/// <summary>Serializes validation and replacement of a canonical path among Basalt processes.</summary>
internal static class FilePublicationLock
{
    internal static void Run(string path, Action action, CancellationToken cancellationToken = default)
    {
        using var mutex = new Mutex(false, NameForPath(path));
        Acquire(mutex, cancellationToken);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static void RunBatch(IEnumerable<string> paths, Action action)
    {
        // A shared order keeps concurrent batches from locking each other's next destination.
        var names = paths.Select(NameForPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var acquired = new Stack<Mutex>();
        try
        {
            foreach (var name in names)
            {
                var mutex = new Mutex(false, name);
                try
                {
                    Acquire(mutex, CancellationToken.None);
                }
                catch
                {
                    mutex.Dispose();
                    throw;
                }
                acquired.Push(mutex);
            }

            action();
        }
        finally
        {
            while (acquired.TryPop(out var mutex))
            {
                using (mutex)
                    mutex.ReleaseMutex();
            }
        }
    }

    private static string NameForPath(string path)
    {
        var lockPath = PathIdentity.Comparison == StringComparison.OrdinalIgnoreCase
            ? path.ToUpperInvariant()
            : path;
        var pathDigest = SHA256.HashData(Encoding.UTF8.GetBytes(lockPath));
        return "Basalt.DocumentSave." + Convert.ToHexString(pathDigest);
    }

    private static void Acquire(Mutex mutex, CancellationToken cancellationToken)
    {
        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            while (!mutex.WaitOne(50));
        }
        catch (AbandonedMutexException)
        {
            // Ownership was granted. The previous process may have published before it stopped.
        }
    }
}
