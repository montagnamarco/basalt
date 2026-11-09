using System.Diagnostics;

namespace Basalt.Workspace;

/// <summary>Lists configured anonymous HTTPS package sources using the installed NuGet CLI.</summary>
public sealed class NuGetConfiguredSources
{
    private readonly Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Output)>> _run;

    /// <summary>Uses the installed dotnet CLI to read source configuration.</summary>
    public NuGetConfiguredSources() : this(RunAsync)
    {
    }

    internal NuGetConfiguredSources(Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, string Output)>> run) =>
        _run = run;

    /// <summary>Lists enabled HTTPS endpoints in the project directory's NuGet configuration context.</summary>
    public Task<IReadOnlyList<Uri>> ListAsync(string projectDirectory, CancellationToken cancellationToken = default) =>
        ListAsync(projectDirectory, null, cancellationToken);

    internal async Task<IReadOnlyList<Uri>> ListAsync(
        string projectDirectory, string? configFile, CancellationToken cancellationToken = default)
    {
        var start = DotnetProcess.CreateStartInfo(projectDirectory);
        start.Environment[DotnetProcess.LanguageVariable] = "en";
        start.ArgumentList.Add("nuget");
        start.ArgumentList.Add("list");
        start.ArgumentList.Add("source");
        start.ArgumentList.Add("--format");
        start.ArgumentList.Add("Short");
        if (configFile is not null)
        {
            start.ArgumentList.Add("--configfile");
            start.ArgumentList.Add(configFile);
        }

        var (exitCode, output) = await _run(start, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) throw new InvalidOperationException("Configured sources could not be loaded.");

        return Parse(output);
    }

    internal static IReadOnlyList<Uri> Parse(string output)
    {
        var sources = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 3 || line[1] != ' ' || line[0] is not ('E' or 'D'))
                throw new InvalidDataException("The configured source list could not be read.");

            if (line[0] != 'E') continue;
            if (!Uri.TryCreate(line[2..].Trim(), UriKind.Absolute, out var source)
                || source.Scheme != Uri.UriSchemeHttps
                || source.UserInfo.Length != 0 || source.Query.Length != 0 || source.Fragment.Length != 0)
                continue;

            var added = seen.Add(source.AbsoluteUri);
            if (added) sources.Add(source);
        }

        return sources;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = start };
        var started = process.Start();
        if (!started) throw new InvalidOperationException("Configured sources could not be loaded.");

        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            throw;
        }
    }
}
