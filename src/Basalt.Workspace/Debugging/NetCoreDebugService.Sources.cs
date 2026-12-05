using System.Text.Json.Nodes;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    private readonly Dictionary<string, string> _debugModulePaths = new(StringComparer.Ordinal);
    internal (string Server, HttpClient Client)? SymbolServerForTests { get; set; }

    private Task PrepareLaunchSymbolsAsync(string assemblyPath, CancellationToken cancellationToken) =>
        SymbolServerForTests is { } testServer
            ? PortableSymbolDownload.PrepareAsync(assemblyPath, testServer.Server, testServer.Client, cancellationToken)
            : PortableSymbolDownload.PrepareFromEnvironmentAsync(assemblyPath, cancellationToken);

    private void TrackDebugModule(object? sender, JsonObject? body)
    {
        var module = body?["module"];
        if (module?["id"]?.ToJsonString() is not { } id) return;

        lock (_stopStateGate)
        {
            if (!ReferenceEquals(sender, _client)) return;

            if (body?["reason"]?.GetValue<string>() == "removed")
                _debugModulePaths.Remove(id);
            else if (module["path"]?.GetValue<string>() is { } path && Path.IsPathFullyQualified(path))
                _debugModulePaths[id] = path;
        }
    }

    /// <summary>Reads embedded source from the loaded module associated with a frame.</summary>
    public async Task<string?> ReadEmbeddedSourceAsync(StackFrame frame, DebugStopContext context)
    {
        if (LocateDocument(frame, context) is not { } document) return null;

        var source = await Task.Run(() => EmbeddedDebugSource.Read(document.Module, document.Path)).ConfigureAwait(false);
        if (source is null || !ReferenceEquals(CurrentStopContext, context)) return null;

        using var buffer = new MemoryStream(source, writable: false);
        using var reader = new StreamReader(buffer);
        return reader.ReadToEnd();
    }

    internal async Task<SourceLinkDocument?> ReadSourceLinkAsync(StackFrame frame, DebugStopContext context)
    {
        if (LocateDocument(frame, context) is not { } document) return null;

        var link = await Task.Run(() => SourceLinkDocument.Read(document.Module, document.Path)).ConfigureAwait(false);
        return ReferenceEquals(CurrentStopContext, context) ? link : null;
    }

    private (string Module, string Path)? LocateDocument(StackFrame frame, DebugStopContext context)
    {
        if (frame.ModuleId is not { } id || frame.DebugDocumentPath is not { } path) return null;

        lock (_stopStateGate)
        {
            return ReferenceEquals(CurrentStopContext, context) && _debugModulePaths.TryGetValue(id, out var module)
                ? (module, path)
                : null;
        }
    }
}
