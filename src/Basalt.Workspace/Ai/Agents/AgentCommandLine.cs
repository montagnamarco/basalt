using System.Text;
using System.Text.RegularExpressions;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Ai.Agents;

/// <summary>What to start: a program and its arguments, or a raw command line when a shell has to read it.</summary>
internal sealed record AgentCommand(string FileName, IReadOnlyList<string> Arguments, string? RawArguments = null);

/// <summary>
/// Turns the program the IDE found into something Windows can start.
///
/// npm installs agents as .cmd and .ps1 shims. Starting a .cmd directly makes
/// cmd.exe re-read the arguments, so a value such as <c>a" &amp; calc</c> would
/// run a command. The shim only forwards to node, so the script is started by
/// node instead; when that cannot be read, cmd.exe is used with arguments that
/// are refused unless they are plain.
/// </summary>
internal static partial class AgentCommandLine
{
    public static AgentCommand Resolve(string program, IReadOnlyList<string> arguments) =>
        Resolve(program, arguments, OperatingSystem.IsWindows(), File.Exists, ReadShim);

    internal static AgentCommand Resolve(
        string program,
        IReadOnlyList<string> arguments,
        bool isWindows,
        Func<string, bool> exists,
        Func<string, string?> readShim)
    {
        if (!isWindows) return new AgentCommand(program, arguments);

        var extension = Path.GetExtension(program).ToLowerInvariant();

        if (extension == ".ps1")
        {
            string[] prefix = ["-NoProfile", "-File", program];
            return new AgentCommand("powershell.exe", [.. prefix, .. arguments]);
        }

        if (extension is not (".cmd" or ".bat")) return new AgentCommand(program, arguments);

        var viaNode = ResolveNpmShim(program, arguments, exists, readShim);
        if (viaNode is not null) return viaNode;

        return ThroughCmd(program, arguments);
    }

    private static AgentCommand? ResolveNpmShim(
        string program, IReadOnlyList<string> arguments, Func<string, bool> exists, Func<string, string?> readShim)
    {
        var text = readShim(program);
        if (text is null) return null;

        var match = NpmScript().Match(text);
        if (!match.Success) return null;

        var folder = Path.GetDirectoryName(program) ?? "";
        var script = Path.Combine(folder, match.Groups["script"].Value.Replace('\\', Path.DirectorySeparatorChar));
        var bundledNode = Path.Combine(folder, "node.exe");
        var node = exists(bundledNode) ? bundledNode : "node";

        return new AgentCommand(node, [script, .. arguments]);
    }

    private static AgentCommand ThroughCmd(string program, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        line.Append("\"\"").Append(Plain(program)).Append('"');

        foreach (var argument in arguments) line.Append(" \"").Append(Plain(argument)).Append('"');

        line.Append('"');

        return new AgentCommand("cmd.exe", [], $"/d /s /c {line}");
    }

    /// <summary>An argument cmd.exe will pass on unchanged, or an exception: quoting cannot make the rest safe.</summary>
    private static string Plain(string value)
    {
        var isRisky = value.IndexOfAny(['"', '%', '^', '&', '|', '<', '>', '!', '\r', '\n', '\0']) >= 0
            || value.EndsWith('\\');

        if (isRisky) throw new NotSupportedException(Localizer.Get(StringKeys.AgentSessionUnsafeArgument, value));

        return value;
    }

    private static string? ReadShim(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>npm writes <c>"%_prog%"  "%dp0%\node_modules\pkg\bin\tool.js" %*</c>.</summary>
    [GeneratedRegex("\"%dp0%\\\\(?<script>node_modules\\\\[^\"%]+\\.(?:c|m)?js)\"", RegexOptions.IgnoreCase)]
    private static partial Regex NpmScript();
}
