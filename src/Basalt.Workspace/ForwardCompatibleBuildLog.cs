using Microsoft.Build.Logging;

namespace Basalt.Workspace;

/// <summary>
/// Replays an MSBuild binary log that a newer MSBuild than the one loaded here may have written.
/// </summary>
/// <remarks>
/// The log is written by the SDK the project's folder resolves to, which is the
/// newest one installed unless a global.json pins another; it is read by the
/// MSBuild of this process's own runtime. With .NET SDK 11 installed beside
/// SDK 10 the default replay refused the newer format, so compiler constants
/// and settings metadata were lost for every project without a global.json.
/// Measured with SDK 11.0.100 writing and SDK 10.0.401 reading one build: log
/// format 28, minimum reader 18, 2605 events and all 198 imports delivered,
/// and a single record of a kind the reader does not know (36) skipped.
/// </remarks>
internal static class ForwardCompatibleBuildLog
{
    /// <summary>
    /// Creates a replay that skips what this MSBuild cannot read and reports each record it dropped.
    /// </summary>
    /// <param name="onDroppedRecord">
    /// Called when a record of a kind this MSBuild knows could not be read and was
    /// dropped. Record kinds it does not know at all are skipped silently: they
    /// cannot be one of the kinds a caller subscribes to. Omitted by a caller
    /// that already reports what it could not find in the log.
    /// </param>
    internal static BinaryLogReplayEventSource CreateReplay(Action? onDroppedRecord = null)
    {
        var replay = new BinaryLogReplayEventSource();

        // Set through reflection because the accessor differs between the MSBuild
        // this project compiles against (a plain setter) and the one the SDK loads
        // at run time (init-only): a direct assignment compiled, then failed with
        // MissingMethodException under SDK 10.0.401.
        var forwardCompatibility = typeof(BinaryLogReplayEventSource).GetProperty("AllowForwardCompatibility");
        if (forwardCompatibility is null || !forwardCompatibility.CanWrite) return replay;

        forwardCompatibility.SetValue(replay, true);

        // A forward-compatible replay refuses to start without a subscriber.
        replay.RecoverableReadError += readError =>
        {
            if (readError.ErrorType == ReaderErrorType.UnknownFormatOfEventData) onDroppedRecord?.Invoke();
        };

        return replay;
    }
}
