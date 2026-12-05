using System.Text.Json;
using Basalt.Core.Settings;
using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

/// <summary>Stores one solution's UI state beside the solution in its .user file.</summary>
internal static class SolutionUserSessionStore
{
    private const string Marker = "BasaltSolutionSession";
    private const int CurrentVersion = 1;

    private sealed class UserFile
    {
        public string? Format { get; set; }
        public int Version { get; set; }
        public SolutionSession? Session { get; set; }
    }

    // Microsoft.Common.CurrentVersion.targets imports
    // "$(MSBuildProjectFullPath).user" while building a project, so a session
    // file named exactly "<project>.user" breaks every build of that project
    // with MSB4025. A solution file is never imported this way — .sln/.slnx
    // are not MSBuild project XML, so MSBuild never looks for a ".user" beside
    // them — which keeps the historical name safe there and nowhere else.
    // For a project the file is "<project>.basalt.user": MSBuild imports only
    // the exact "<project>.user", so this is never read as MSBuild XML, and it
    // still ends in ".user" so the Solution Explorer hides it and the usual
    // "*.user" gitignore rule covers it.
    private const string ProjectSessionSuffix = ".basalt.user";

    internal static string PathFor(string solutionPath) =>
        IsSolutionFile(solutionPath) ? solutionPath + ".user" : solutionPath + ProjectSessionSuffix;

    private static bool IsSolutionFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    internal static SolutionSession? Read(string solutionPath) =>
        ReadFrom(PathFor(solutionPath), solutionPath);

    private static SolutionSession? ReadFrom(string path, string solutionPath)
    {
        try
        {
            if (!File.Exists(path)) return null;

            var file = JsonSerializer.Deserialize<UserFile>(File.ReadAllText(path));
            if (file is not { Format: Marker, Version: CurrentVersion, Session: { } session })
                return null;

            if (string.Equals(session.SolutionPath, solutionPath, StringComparison.Ordinal))
                return session;

            if (session.SolutionPath is not { Length: > 0 } savedPath || !Path.IsPathFullyQualified(savedPath))
                return null;

            // Compare the actual on-disk spellings so case-sensitive volumes can keep distinct sessions.
            return string.Equals(PathIdentity.Canonical(savedPath), PathIdentity.Canonical(solutionPath),
                StringComparison.Ordinal) ? session : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // A corrupt or foreign .user file must not prevent the solution opening.
            return null;
        }
    }

    internal static bool Write(SolutionSession session)
    {
        if (session.SolutionPath.Length == 0 || !File.Exists(session.SolutionPath))
            return false;

        var path = PathFor(session.SolutionPath);
        var replacingExistingFile = File.Exists(path);
        if (replacingExistingFile && Read(session.SolutionPath) is null)
            return false;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var staged = false;
        try
        {
            var destination = new FileInfo(path);
            if (destination.LinkTarget is not null || (destination.Exists && destination.IsReadOnly))
                return false;

            var file = new UserFile { Format = Marker, Version = CurrentVersion, Session = session };
            var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temporary, streamOptions))
            {
                staged = true;
                JsonSerializer.Serialize(stream, file, new JsonSerializerOptions { WriteIndented = true });
                if (!OperatingSystem.IsWindows() && replacingExistingFile)
                    File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));

                stream.Flush(flushToDisk: true);
            }

            if (replacingExistingFile && Read(session.SolutionPath) is null)
                return false;

            if (OperatingSystem.IsWindows() && replacingExistingFile)
                File.Replace(temporary, path, destinationBackupFileName: null, ignoreMetadataErrors: false);
            else
                File.Move(temporary, path, overwrite: replacingExistingFile);

            staged = false;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (staged)
            {
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
