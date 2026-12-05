using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Basalt.Workspace.Debugging;

internal static class PortableSymbolDownload
{
    private const int MaximumSymbolBytes = 64 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    internal static Task PrepareFromEnvironmentAsync(string assemblyPath, CancellationToken cancellationToken = default)
    {
        var server = Environment.GetEnvironmentVariable("BASALT_SYMBOL_SERVER");
        return string.IsNullOrWhiteSpace(server)
            ? Task.CompletedTask
            : Task.Run(() => PrepareAsync(assemblyPath, server, client: null, cancellationToken), cancellationToken);
    }

    internal static async Task PrepareAsync(
        string assemblyPath, string server, HttpClient? client, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(server.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps || baseUri.UserInfo.Length != 0
            || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0)
            return;

        assemblyPath = Path.GetFullPath(assemblyPath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            foreach (var module in LocalModules(assemblyPath, timeout.Token))
                await PrepareModuleAsync(module, baseUri, client ?? Client, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Share the startup budget across the dependency graph.
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            // A component may lack a resolvable local dependency graph.
        }
    }

    private static IEnumerable<string> LocalModules(string entryAssembly, CancellationToken cancellationToken)
    {
        yield return entryAssembly;
        var root = Path.TrimEndingDirectorySeparator(PathIdentity.Canonical(Path.GetDirectoryName(entryAssembly)!))
            + Path.DirectorySeparatorChar;
        var resolver = new AssemblyDependencyResolver(entryAssembly);
        var visited = new HashSet<string>(PathIdentity.Comparer) { PathIdentity.Canonical(entryAssembly) };
        var pending = new Queue<string>();
        pending.Enqueue(entryAssembly);
        while (pending.TryDequeue(out var module))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var reference in AssemblyReferences(module))
            {
                var path = resolver.ResolveAssemblyToPath(new AssemblyName { Name = reference });
                if (path is null) continue;

                var resolved = PathIdentity.Canonical(path);
                if (!resolved.StartsWith(root, PathIdentity.Comparison) || !visited.Add(resolved)) continue;

                pending.Enqueue(resolved);
                yield return resolved;
            }
        }
    }

    private static string[] AssemblyReferences(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var image = new PEReader(stream);
            if (!image.HasMetadata) return [];

            var metadata = image.GetMetadataReader();
            return [.. metadata.AssemblyReferences.Select(reference =>
                metadata.GetString(metadata.GetAssemblyReference(reference).Name))];
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static async Task PrepareModuleAsync(
        string assemblyPath, Uri baseUri, HttpClient client, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = PortablePdbIdentity.Read(assemblyPath);
        if (identity is null || identity.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return;

        var destination = Path.Combine(Path.GetDirectoryName(assemblyPath)!, identity.FileName);
        if (File.Exists(destination)) return;

        var staging = destination + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            var url = new Uri(baseUri, identity.SymbolStorePath);
            using var response = await client.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumSymbolBytes)
                return;

            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (!await CopySymbolsAsync(response.Content, file, cancellationToken).ConfigureAwait(false)) return;

                file.Position = 0;
                if (!identity.Matches(file)) return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (identity != PortablePdbIdentity.Read(assemblyPath)) return;

            File.Move(staging, destination, overwrite: false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            // A missing, unavailable or unwritable PDB must not prevent launch.
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> CopySymbolsAsync(
        HttpContent content, Stream destination, CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (destination.Length + count > MaximumSymbolBytes) return false;

            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }
}
