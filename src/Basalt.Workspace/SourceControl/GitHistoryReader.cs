using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Basalt.Core.Localization;
using Basalt.Core.Services;

namespace Basalt.Workspace.SourceControl;

/// <summary>
/// Reads the whole history of a repository, every branch, in batches while git
/// is still writing it.
/// </summary>
/// <remarks>
/// It runs the same "git" executable the rest of the source control code runs,
/// so it behaves the same on every platform and adds no dependency. A
/// repository of a hundred thousand commits is read in a few seconds, and the
/// first screenful arrives after the first small batch: the caller never waits
/// for the whole log to see the newest commits. Everything here is safe to call
/// on a thread-pool thread.
/// </remarks>
public sealed class GitHistoryReader
{
    /// <summary>Field separator: a control character never present in a commit's metadata.</summary>
    private const char FieldSeparator = '\u001f';

    private readonly string _repositoryPath;

    public GitHistoryReader(string repositoryPath) => _repositoryPath = repositoryPath;

    /// <summary>
    /// Every commit of every branch and tag, children before parents.
    /// </summary>
    /// <param name="firstBatchSize">A small first batch so the list can paint at once.</param>
    /// <param name="batchSize">The size of every later batch.</param>
    /// <remarks>
    /// "--topo-order" rather than the default date order: the lane layout needs
    /// every commit to come before its parents, and date order only promises it
    /// when clocks agree. Signatures are switched off because a configured
    /// "log.showSignature" would print verification text into the stream.
    /// </remarks>
    public async IAsyncEnumerable<IReadOnlyList<HistoryCommit>> ReadAsync(
        int firstBatchSize,
        int batchSize,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var format = string.Join(
            FieldSeparator,
            "%H", "%P", "%an", "%aI", "%D", "%s");

        using var process = Start(
        [
            "-c", "log.showSignature=false",
            "log", "--all", "--topo-order", "--decorate=full", $"--format={format}"
        ]);

        // Drained as it arrives: an unread error pipe fills and stops git.
        var errors = process.StandardError.ReadToEndAsync(ct);

        try
        {
            var limit = Math.Max(1, firstBatchSize);
            var batch = new List<HistoryCommit>(limit);

            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (ParseLine(line) is not { } commit) continue;

                batch.Add(commit);

                if (batch.Count < limit) continue;

                yield return batch;

                limit = Math.Max(1, batchSize);
                batch = new List<HistoryCommit>(limit);
            }

            if (batch.Count > 0) yield return batch;

            await process.WaitForExitAsync(ct).ConfigureAwait(false);

            var errorText = await errors.ConfigureAwait(false);

            // An empty list from a repository that git could not read must not
            // look like a repository without commits.
            if (process.ExitCode != 0) throw Failure(errorText);
        }
        finally
        {
            StopIfRunning(process);
        }
    }

    /// <summary>Reads one line of the log format, or null if it is not a commit.</summary>
    public static HistoryCommit? ParseLine(string line)
    {
        // The subject is the last field and takes whatever remains, so a subject
        // that itself contains the separator is not cut short.
        var parts = line.Split(FieldSeparator, 6);

        if (parts.Length < 6) return null;
        if (parts[0].Length == 0) return null;

        if (!DateTimeOffset.TryParse(
                parts[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
        {
            return null;
        }

        return new HistoryCommit(
            parts[0],
            parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
            parts[2],
            when,
            parts[5],
            ParseRefs(parts[4]));
    }

    /// <summary>
    /// Turns "HEAD -> refs/heads/main, tag: refs/tags/v1, refs/remotes/origin/main"
    /// into named, classified refs.
    /// </summary>
    /// <remarks>
    /// The full names are what tells a local branch from a remote one: with the
    /// short names "feature/login" and "origin/main" look alike.
    /// </remarks>
    public static IReadOnlyList<HistoryRef> ParseRefs(string decoration)
    {
        if (decoration.Length == 0) return [];

        var refs = new List<HistoryRef>();

        foreach (var entry in decoration.Split(
                     ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry == "HEAD")
            {
                refs.Add(new HistoryRef("HEAD", HistoryRefKind.Other, IsHead: true));
                continue;
            }

            var isHead = entry.StartsWith("HEAD -> ", StringComparison.Ordinal);
            var name = isHead ? entry["HEAD -> ".Length..] : entry;

            var isTag = name.StartsWith("tag: ", StringComparison.Ordinal);

            if (isTag) name = name["tag: ".Length..];

            if (TryClassify(name, isTag, out var parsed)) refs.Add(parsed with { IsHead = isHead });
        }

        return refs;
    }

    private static bool TryClassify(string fullName, bool isTag, out HistoryRef reference)
    {
        const string LocalPrefix = "refs/heads/";
        const string RemotePrefix = "refs/remotes/";
        const string TagPrefix = "refs/tags/";

        reference = new HistoryRef(fullName, HistoryRefKind.Other, IsHead: false);

        if (fullName.StartsWith(LocalPrefix, StringComparison.Ordinal))
        {
            reference = reference with { Name = fullName[LocalPrefix.Length..], Kind = HistoryRefKind.LocalBranch };
            return true;
        }

        if (fullName.StartsWith(RemotePrefix, StringComparison.Ordinal))
        {
            var remoteName = fullName[RemotePrefix.Length..];

            // The symbolic "origin/HEAD" duplicates the branch it points at.
            if (remoteName.EndsWith("/HEAD", StringComparison.Ordinal)) return false;

            reference = reference with { Name = remoteName, Kind = HistoryRefKind.RemoteBranch };
            return true;
        }

        if (isTag || fullName.StartsWith(TagPrefix, StringComparison.Ordinal))
        {
            var tagName = fullName.StartsWith(TagPrefix, StringComparison.Ordinal)
                ? fullName[TagPrefix.Length..]
                : fullName;

            reference = reference with { Name = tagName, Kind = HistoryRefKind.Tag };
            return true;
        }

        // "refs/stash" and anything else git decorates: shown by its last segment.
        var slash = fullName.LastIndexOf('/');

        reference = reference with { Name = slash >= 0 ? fullName[(slash + 1)..] : fullName };

        return true;
    }

    /// <summary>
    /// A short text that changes whenever a branch, a tag or HEAD moves.
    /// </summary>
    /// <remarks>
    /// The history window refreshes on every save and every stage; comparing
    /// this text to the last one it loaded is how it avoids reading a very long
    /// log again for a change that did not touch it.
    /// </remarks>
    public async Task<string> GetSignatureAsync(CancellationToken ct = default)
    {
        var refs = await RunAsync(
            ["for-each-ref", "--format=%(objectname) %(refname)"], ct).ConfigureAwait(false);

        if (refs.ExitCode != 0) throw Failure(refs.Error);

        // Fails in a repository without a commit, where there is nothing to add.
        var head = await RunAsync(
            ["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"], ct).ConfigureAwait(false);

        return refs.Output + "\n" + (head.ExitCode == 0 ? head.Output : "");
    }

    /// <summary>
    /// The files a commit changed against its first parent, renames detected.
    /// </summary>
    /// <remarks>
    /// A merge is compared with its first parent, which is the question "what
    /// did merging this bring in?". "diff-tree" with NUL separators keeps file
    /// names with spaces or quotes intact.
    /// </remarks>
    public async Task<IReadOnlyList<CommitFileChange>> GetFilesAsync(
        HistoryCommit commit, CancellationToken ct = default)
    {
        string[] arguments = commit.Parents.Count == 0
            ? ["diff-tree", "--root", "-r", "--no-commit-id", "--name-status", "-z", "-M", commit.Sha]
            : ["diff-tree", "-r", "--no-commit-id", "--name-status", "-z", "-M", commit.Parents[0], commit.Sha];

        var result = await RunAsync(arguments, ct).ConfigureAwait(false);

        if (result.ExitCode != 0) throw Failure(result.Error);

        return ParseNameStatus(result.Output);
    }

    /// <summary>Reads "diff-tree --name-status -z" output.</summary>
    public static IReadOnlyList<CommitFileChange> ParseNameStatus(string output)
    {
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<CommitFileChange>();

        for (var index = 0; index < tokens.Length; index++)
        {
            var status = tokens[index];
            var hasTwoPaths = status.StartsWith('R') || status.StartsWith('C');
            var needed = hasTwoPaths ? 2 : 1;

            if (index + needed >= tokens.Length) break;

            if (hasTwoPaths)
            {
                files.Add(new CommitFileChange(
                    tokens[index + 2], MapStatus(status[0]), OldPath: tokens[index + 1]));
            }
            else
            {
                files.Add(new CommitFileChange(tokens[index + 1], MapStatus(status[0])));
            }

            index += needed;
        }

        return files;
    }

    private static FileChangeKind MapStatus(char status) => status switch
    {
        'A' or 'C' => FileChangeKind.Added,
        'D' => FileChangeKind.Deleted,
        'R' => FileChangeKind.Renamed,
        'U' => FileChangeKind.Conflicted,
        _ => FileChangeKind.Modified
    };

    /// <summary>The unified diff of one file in a commit, against the commit's first parent.</summary>
    public async Task<string> GetFileDiffAsync(
        HistoryCommit commit, CommitFileChange file, CancellationToken ct = default)
    {
        var paths = new List<string> { ":(top,literal)" + file.Path };

        // Both names, or a renamed file shows as a whole new file.
        if (file.OldPath is { Length: > 0 } oldPath) paths.Add(":(top,literal)" + oldPath);

        string[] arguments = commit.Parents.Count == 0
            ? ["show", "--no-color", "--format=", commit.Sha, "--", .. paths]
            : ["diff", "--no-color", "-M", commit.Parents[0], commit.Sha, "--", .. paths];

        var result = await RunAsync(arguments, ct).ConfigureAwait(false);

        if (result.ExitCode != 0) throw Failure(result.Error);

        return result.Output;
    }

    private Process Start(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        // Read-only, as in GitSourceControlService: no index refresh behind a read.
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException(Localizer.Get(StringKeys.GitCannotStart));
    }

    /// <summary>What git said when it failed, or a sentence saying that it did.</summary>
    private static InvalidOperationException Failure(string errorText)
    {
        var message = errorText.Trim();

        return new InvalidOperationException(
            message.Length > 0 ? message : Localizer.Get(StringKeys.GitCommandFailed));
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(string[] arguments, CancellationToken ct)
    {
        using var process = Start(arguments);

        // Both pipes are read at once: waiting for exit first can deadlock on large output.
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        return (process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
    }

    private static void StopIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already gone between the check and the kill.
        }
    }
}
