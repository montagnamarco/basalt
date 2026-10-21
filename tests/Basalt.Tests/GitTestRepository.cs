using System.Diagnostics;
using System.Text;

namespace Basalt.Tests;

/// <summary>
/// A throw-away git repository in the temp folder, made with the real git
/// executable.
/// </summary>
/// <remarks>
/// Nothing from the machine decides what a test does: the user's global and
/// system configuration are switched off, and the repository carries its own
/// identity, so the tests pass on a clean CI machine that has no
/// <c>user.name</c> set and on a developer's that signs every commit.
/// </remarks>
public sealed class GitTestRepository : IDisposable
{
    private int _commitCount;

    private GitTestRepository(string root) => Root = root;

    public string Root { get; }

    public static GitTestRepository Create(string prefix = "basalt-git-test-")
    {
        var repository = new GitTestRepository(Directory.CreateTempSubdirectory(prefix).FullName);

        repository.Run("init", "-q", "-b", "main");
        repository.Run("config", "user.name", "Basalt Test");
        repository.Run("config", "user.email", "test@example.com");
        repository.Run("config", "commit.gpgsign", "false");

        return repository;
    }

    /// <summary>Runs git in the repository and returns what it printed; throws if it fails.</summary>
    public string Run(params string[] arguments) => RunWithInput(null, arguments);

    public string RunWithInput(string? input, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false
        };

        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, ".no-global-gitconfig");

        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;

        // Both pipes are drained at once so a large answer cannot fill one and stall git.
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();

        if (input is not null)
        {
            var bytes = new UTF8Encoding(false).GetBytes(input);

            process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            process.StandardInput.Close();
        }

        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed: {errors.GetAwaiter().GetResult()}");
        }

        return output.GetAwaiter().GetResult();
    }

    /// <summary>Writes a file, commits it, and returns the new commit's id.</summary>
    public string Commit(string fileName, string content, string message)
    {
        var path = Path.Combine(Root, fileName);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);

        Run("add", "-A");

        // Dates one second apart: commits made in the same second would tie, and
        // a test about order must not depend on how fast the machine is.
        var date = $"{1_700_000_000 + ++_commitCount} +0000";

        CommitWithDate(message, date);

        return Run("rev-parse", "HEAD").Trim();
    }

    private void CommitWithDate(string message, string date)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, ".no-global-gitconfig");
        info.Environment["GIT_AUTHOR_DATE"] = date;
        info.Environment["GIT_COMMITTER_DATE"] = date;

        foreach (var argument in new[] { "commit", "-q", "-m", message }) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();

        process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git commit failed: {errors.GetAwaiter().GetResult()}");
    }

    public void Dispose()
    {
        try
        {
            // Git marks object files read-only, which Windows refuses to delete.
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
