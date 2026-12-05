using System.Text.Json.Nodes;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    private sealed record ExceptionFrameReferences(int Generation, int ThreadId, IReadOnlyList<FrameRef> Frames);

    private volatile ExceptionFrameReferences? _exceptionFrameReferences;

    private async Task<IReadOnlyList<FrameRef>> ResolveFrameReferencesAsync(
        IDapConnection client, JsonArray frames, int threadId, int generation, CancellationToken ct)
    {
        var listed = frames.OfType<JsonObject>().ToArray();
        if (_stopReason != "exception" || listed.Length == 0 || HasModuleId(listed[0]))
            return ReferencesWithOffset(listed, 0);

        if (_exceptionFrameReferences is { } cached && cached.Generation == generation && cached.ThreadId == threadId)
            return cached.Frames;

        var references = await ReadPagedExceptionFramesAsync(client, listed, threadId, ct).ConfigureAwait(false);
        if (references is null)
        {
            var offset = await FrameIdShiftAsync(client, listed, ct).ConfigureAwait(false);
            references = ReferencesWithOffset(listed, offset);
        }

        _exceptionFrameReferences = new ExceptionFrameReferences(generation, threadId, references);
        return references;
    }

    private static FrameRef[] ReferencesWithOffset(IEnumerable<JsonObject> listed, int? offset) =>
        [.. listed.Select(frame => new FrameRef(frame["id"]?.GetValue<int>() + offset, SourcePathOf(frame)))];

    private static async Task<FrameRef[]?> ReadPagedExceptionFramesAsync(
        IDapConnection client, JsonObject[] listed, int threadId, CancellationToken ct)
    {
        // netcoredbg can substitute exception text for a page starting in
        // runtime frames. A page at a managed source frame exposes its real ID.
        var references = ReferencesWithOffset(listed, null);
        var searchFrom = 0;
        var returnedManagedFrame = false;
        for (var start = 0; start < listed.Length + HiddenFramesLimit && searchFrom < listed.Length; start++)
        {
            var response = await client.SendAsync("stackTrace", new JsonObject
            {
                ["threadId"] = threadId,
                ["startFrame"] = start,
                ["levels"] = 1,
            }, ct).ConfigureAwait(false);

            if (response["body"]?["stackFrames"] is not JsonArray { Count: 1 } page
                || page[0] is not JsonObject candidate)
                break;

            if (!HasModuleId(candidate)
                || candidate["id"]?.GetValue<int>() is not int frameId)
                continue;

            returnedManagedFrame = true;
            var match = Array.FindIndex(listed, searchFrom, reported => SameSourceFrame(reported, candidate));
            if (match < 0) continue;

            references[match] = new FrameRef(frameId, SourcePathOf(listed[match]));
            searchFrom = match + 1;
        }

        return returnedManagedFrame ? references : null;
    }

    private static bool HasModuleId(JsonObject frame) =>
        frame["moduleId"] is JsonValue module
        && (module.TryGetValue<string>(out var text) ? !string.IsNullOrEmpty(text) : module.TryGetValue<int>(out _));

    private static bool SameSourceFrame(JsonObject reported, JsonObject candidate) =>
        reported["line"]?.GetValue<int>() == candidate["line"]?.GetValue<int>()
        && string.Equals(SourcePathOf(reported), SourcePathOf(candidate), PathIdentity.Comparison)
        && string.Equals(MethodPath(reported), MethodPath(candidate), StringComparison.Ordinal);

    private static string? MethodPath(JsonObject frame)
    {
        var name = frame["name"]?.GetValue<string>();
        var parameters = name?.IndexOf('(') ?? -1;
        return parameters < 0 ? name : name![..parameters];
    }
}
