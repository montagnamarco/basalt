using System.Net;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Basalt.Workspace.Projects;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace;

/// <summary>
/// Filesystem side of Solution Explorer's New File, New Folder, Rename and
/// Delete commands: validating a name and creating or removing entries.
///
/// Kept apart from the window and from Roslyn so what touches the
/// filesystem can be tested with a temporary directory and nothing else.
/// </summary>
public static class ExplorerFileOperations
{
    // NuGet uses these item values as package IDs, even when they resemble file names.
    private static readonly HashSet<string> PackageIdItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "PackageReference",
        "PackageVersion",
        "PackageDownload"
    };

    /// <summary>
    /// Whether a name is a Visual Basic reserved word. Such a name cannot
    /// declare a type unescaped (a Class named End would not compile), so the
    /// new-item commands refuse it. Asked of the compiler's own lexer, so the
    /// answer is the one the compiler gives, not a list kept here.
    /// </summary>
    public static bool IsVisualBasicReservedWord(string name) =>
        SyntaxFacts.IsReservedKeyword(SyntaxFacts.GetKeywordKind(name));

    /// <summary>What is wrong with a name the user typed, or <see cref="None"/> when it is fine.</summary>
    public enum NameProblem
    {
        None,
        Empty,
        InvalidCharacters,
        AlreadyExists
    }

    /// <summary>
    /// Checks a name against the rules a file or folder name must follow,
    /// and against what is already in the directory.
    /// </summary>
    /// <param name="ignorePath">
    /// The entry being renamed, so renaming "Foo" to "foo" — the same entry
    /// under a different case — is not refused as already existing.
    /// </param>
    public static NameProblem Validate(string name, string directory, string? ignorePath = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return NameProblem.Empty;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return NameProblem.InvalidCharacters;

        var target = Path.Combine(directory, name);

        if (ignorePath is { Length: > 0 }
            && string.Equals(Path.GetFullPath(target), Path.GetFullPath(ignorePath), PathComparison))
            return NameProblem.None;

        if (File.Exists(target) || Directory.Exists(target)) return NameProblem.AlreadyExists;

        return NameProblem.None;
    }

    /// <summary>Creates an empty file and returns its full path.</summary>
    public static string CreateFile(string directory, string name, string content = "")
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Creates a folder and returns its full path.</summary>
    public static string CreateFolder(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Renames a file or folder on disk and returns the new path.
    ///
    /// A rename that only changes letter case passes through a temporary
    /// name to avoid colliding with itself on a case-insensitive volume.
    /// </summary>
    public static string Rename(string oldPath, string newName, bool isDirectory)
    {
        var directory = Path.GetDirectoryName(oldPath)
            ?? throw new IOException($"'{oldPath}' has no containing folder.");
        var newPath = Path.Combine(directory, newName);

        if (string.Equals(oldPath, newPath, StringComparison.Ordinal)) return oldPath;

        if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
        {
            var temp = Path.Combine(directory, $".basalt-rename-{Guid.NewGuid():N}");
            MoveOne(oldPath, temp, isDirectory);
            try
            {
                MoveOne(temp, newPath, isDirectory);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                // A distinct destination can already exist on a case-sensitive volume.
                try
                {
                    MoveOne(temp, oldPath, isDirectory);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Could not restore '{oldPath}' after the rename failed. The temporary path is '{temp}'.",
                        new AggregateException(moveError, rollbackError));
                }

                throw;
            }
            return newPath;
        }

        if (isDirectory ? Directory.Exists(newPath) : File.Exists(newPath))
            throw new IOException($"'{newName}' already exists.");

        MoveOne(oldPath, newPath, isDirectory);
        return newPath;
    }

    private static void MoveOne(string from, string to, bool isDirectory)
    {
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    /// <summary>
    /// The Designer.vb and .resx that go with a WinForms form's own .vb
    /// file, the way Visual Studio nests them underneath it in Solution
    /// Explorer — present only when they actually exist on disk, since most
    /// .vb files are not a form and have neither.
    /// </summary>
    public static IReadOnlyList<string> FormCompanions(string path)
    {
        if (!IsFormFile(path)) return [];

        var basePath = path[..^".vb".Length];

        return new[] { basePath + ".Designer.vb", basePath + ".resx" }
            .Where(File.Exists)
            .ToArray();
    }

    /// <summary>
    /// A form's own code file: a .vb file that is not itself the generated
    /// Designer.vb half of the pair.
    /// </summary>
    private static bool IsFormFile(string path) =>
        path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Renames a file together with the <see cref="FormCompanions"/> found
    /// for it, so a form's Designer.vb and .resx follow its own .vb file
    /// under the new name instead of being stranded under the old one.
    ///
    /// Returns every (old, new) path actually moved, the given file first.
    /// If a companion's rename fails — its computed target already exists,
    /// most likely — whatever already moved is moved back, so a failure
    /// partway through does not leave the form split across two names.
    /// </summary>
    public static IReadOnlyList<(string OldPath, string NewPath)> RenameFile(string oldPath, string newName) =>
        RelocateFile(oldPath, Path.GetDirectoryName(oldPath)
            ?? throw new IOException($"'{oldPath}' has no containing folder."), newName);

    /// <summary>
    /// Moves a file into <paramref name="targetDirectory"/> under
    /// <paramref name="newName"/>, with its form companions, as
    /// <see cref="RenameFile"/> does for a rename. Moving within the file's
    /// own folder is a rename, so a case-only change keeps working.
    /// </summary>
    public static IReadOnlyList<(string OldPath, string NewPath)> RelocateFile(
        string oldPath, string targetDirectory, string newName, bool updateProjectItems = false) =>
        RelocateFile(oldPath, targetDirectory, newName, updateProjectItems, projects: null);

    /// <summary>Moves a file and can update its references across an open solution.</summary>
    public static IReadOnlyList<(string OldPath, string NewPath)> RelocateFile(
        string oldPath, string targetDirectory, string newName, bool updateProjectItems,
        IReadOnlyList<string>? projects, Action<string>? beforeProjectWrite = null)
    {
        var companionsBefore = FormCompanions(oldPath);
        var moves = new List<(string OldPath, string NewPath)>();

        try
        {
            var newPath = Relocate(oldPath, targetDirectory, newName, isDirectory: false);
            moves.Add((oldPath, newPath));

            if (companionsBefore.Count > 0 && IsFormFile(newPath))
            {
                var newBase = newPath[..^".vb".Length];

                foreach (var companion in companionsBefore)
                {
                    var companionNewName = companion.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileName(newBase + ".Designer.vb")
                        : Path.GetFileName(newBase + ".resx");

                    moves.Add((companion, Relocate(companion, targetDirectory, companionNewName, isDirectory: false)));
                }
            }

            if (updateProjectItems)
                RewriteSolutionProjectPaths(moves, directoryMove: false, projects, beforeProjectWrite);
        }
        catch
        {
            // Back through Relocate, not File.Move: undoing a case-only rename
            // has the same collision with itself that doing it had.
            foreach (var (old, @new) in Enumerable.Reverse(moves))
                if (File.Exists(@new))
                    Relocate(@new, Path.GetDirectoryName(old)!, Path.GetFileName(old), isDirectory: false);

            throw;
        }

        return moves;
    }

    /// <summary>
    /// Moves a file or folder into <paramref name="targetDirectory"/> under
    /// <paramref name="newName"/> and returns the new path. Refuses to
    /// overwrite: a name already taken there is an IOException. Within the
    /// entry's own folder this is a <see cref="Rename"/>.
    /// </summary>
    public static string Relocate(string oldPath, string targetDirectory, string newName, bool isDirectory)
    {
        var currentDirectory = Path.GetDirectoryName(oldPath)
            ?? throw new IOException($"'{oldPath}' has no containing folder.");

        if (string.Equals(Path.GetFullPath(targetDirectory), Path.GetFullPath(currentDirectory), PathComparison))
            return Rename(oldPath, newName, isDirectory);

        var newPath = Path.Combine(targetDirectory, newName);
        if (Exists(newPath, isDirectory)) throw new IOException($"'{newName}' already exists.");

        MoveOne(oldPath, newPath, isDirectory);
        return newPath;
    }

    private static bool Exists(string path, bool isDirectory) =>
        isDirectory ? Directory.Exists(path) : File.Exists(path);

    /// <summary>Moves a directory and updates paths in the projects that reference it.</summary>
    public static string RelocateProjectDirectory(
        string oldPath, string targetDirectory, string newName, IReadOnlyList<string>? projects = null,
        Action<string>? beforeProjectWrite = null, string? solutionPath = null)
    {
        var newPath = Relocate(oldPath, targetDirectory, newName, isDirectory: true);
        if (string.Equals(oldPath, newPath, StringComparison.Ordinal)) return newPath;

        try
        {
            RewriteSolutionProjectPaths([(oldPath, newPath)], directoryMove: true, projects, beforeProjectWrite, solutionPath);
        }
        catch (Exception rewriteError) when (rewriteError is IOException or UnauthorizedAccessException)
        {
            try
            {
                Relocate(newPath, Path.GetDirectoryName(oldPath)!, Path.GetFileName(oldPath), isDirectory: true);
            }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not restore '{oldPath}' after updating the project failed. The directory was moved to '{newPath}'.",
                    new AggregateException(rewriteError, rollbackError));
            }

            throw;
        }

        return newPath;
    }

    /// <summary>
    /// Copies a file (with its form companions) or a folder (with everything
    /// in it) into <paramref name="directory"/>, under the first free name
    /// the way Visual Studio names a copy: "Module1 - Copy.vb", then
    /// "Module1 - Copy (2).vb". Nothing is overwritten: a name is only used
    /// when none of the copy's files already exists, and a copy that fails
    /// part way is removed again.
    /// </summary>
    /// <returns>The new path of the file or folder itself.</returns>
    public static string CopyEntry(string source, string directory, string copySuffix, bool isDirectory)
    {
        var name = Path.GetFileName(source);
        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(source);
        var extension = isDirectory ? "" : Path.GetExtension(source);
        var companions = isDirectory ? [] : FormCompanions(source);

        for (var number = 1; ; number++)
        {
            var copyStem = number == 1 ? stem + copySuffix : $"{stem}{copySuffix} ({number})";
            var target = Path.Combine(directory, copyStem + extension);

            var pairs = new List<(string From, string To)> { (source, target) };
            if (companions.Count > 0 && IsFormFile(target))
            {
                foreach (var companion in companions)
                {
                    var suffix = companion.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase)
                        ? ".Designer.vb"
                        : ".resx";
                    pairs.Add((companion, Path.Combine(directory, copyStem + suffix)));
                }
            }

            if (pairs.Any(pair => Exists(pair.To, isDirectory: false) || Directory.Exists(pair.To))) continue;

            var created = new List<string>();
            try
            {
                foreach (var (from, to) in pairs)
                {
                    if (isDirectory) CopyDirectory(from, to, created);
                    else
                    {
                        File.Copy(from, to, overwrite: false);
                        created.Add(to);
                    }
                }
            }
            catch
            {
                foreach (var path in Enumerable.Reverse(created))
                    if (File.Exists(path)) File.Delete(path);
                throw;
            }

            return pairs[0].To;
        }
    }

    /// <summary>Copies a folder tree into a new folder, recording every file it creates.</summary>
    private static void CopyDirectory(string from, string to, List<string> created)
    {
        Directory.CreateDirectory(to);

        foreach (var file in Directory.EnumerateFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            File.Copy(file, target, overwrite: false);
            created.Add(target);
        }

        foreach (var folder in Directory.EnumerateDirectories(from))
            CopyDirectory(folder, Path.Combine(to, Path.GetFileName(folder)), created);
    }

    /// <summary>
    /// Rewrites the items of the project that holds the moved files, so
    /// entries naming them explicitly follow the rename: the
    /// <c>&lt;Compile Update="Form1.Designer.vb"&gt;&lt;DependentUpon&gt;Form1.vb&lt;/DependentUpon&gt;</c>
    /// pair Visual Studio writes for every form, which nests the designer
    /// file under the form in its Solution Explorer. The SDK finds the files
    /// by its globs either way; a stale entry only breaks that nesting, and
    /// only once the project is opened in Visual Studio again.
    /// </summary>
    /// <remarks>
    /// Edited as text, not as an XML document, so the rest of the file —
    /// comments, attribute order, indentation — is left exactly as it was.
    /// Returns the project file when it changed, otherwise null.
    /// </remarks>
    public static string? RewriteProjectItems(IReadOnlyList<(string OldPath, string NewPath)> moves)
    {
        if (moves.Count == 0 || ProjectContaining(moves[0].OldPath) is not { } project) return null;
        if (PrepareProjectRewrite(project, moves, directoryMove: false) is not { } output) return null;

        WinFormsResourcePublication.Publish([output]);
        return project;
    }

    private static void RewriteSolutionProjectPaths(
        IReadOnlyList<(string OldPath, string NewPath)> moves, bool directoryMove,
        IReadOnlyList<string>? projects, Action<string>? beforeProjectWrite, string? solutionPath = null)
    {
        var oldPath = moves[0].OldPath;
        if (projects is null && ProjectContaining(oldPath) is { } owner)
            projects = [owner];

        var movedDirectory = directoryMove
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath)) + Path.DirectorySeparatorChar
            : null;
        var outputs = new List<(WinFormsResourcePublication.Output Output, string BufferPath)>();
        foreach (var project in (projects ?? []).Distinct(PathIdentity.Comparer))
        {
            var originalProject = Path.GetFullPath(project);
            if (movedDirectory is not null && originalProject.StartsWith(movedDirectory, PathIdentity.Comparison))
            {
                var movedProject = Path.Combine(moves[0].NewPath, originalProject[movedDirectory.Length..]);
                if (File.Exists(movedProject) && PrepareTextRewrite(movedProject, text =>
                    RewriteItemReference(text, Path.GetDirectoryName(originalProject)!, oldPath, moves[0].NewPath,
                        directoryMove: true, newProjectDirectory: Path.GetDirectoryName(movedProject))) is { } movedOutput)
                    outputs.Add((movedOutput, originalProject));
                continue;
            }
            if (!File.Exists(project)) continue;

            if (PrepareProjectRewrite(project, moves, directoryMove) is { } output)
                outputs.Add((output, output.Path));
        }

        if (solutionPath is not null && SolutionFile.IsSolutionFile(solutionPath)
            && PrepareTextRewrite(solutionPath, text =>
                SolutionFile.RewriteMovedProjectPaths(solutionPath, text, oldPath, moves[0].NewPath)) is { } solutionOutput)
            outputs.Add((solutionOutput, solutionOutput.Path));

        foreach (var output in outputs)
            beforeProjectWrite?.Invoke(output.BufferPath);

        if (outputs.Count > 0)
            WinFormsResourcePublication.Publish(outputs.Select(entry => entry.Output).ToArray());
    }

    private static WinFormsResourcePublication.Output? PrepareProjectRewrite(
        string project, IReadOnlyList<(string OldPath, string NewPath)> moves, bool directoryMove)
    {
        var projectDirectory = Path.GetDirectoryName(project)!;
        return PrepareTextRewrite(project, text =>
        {
            foreach (var (oldPath, newPath) in moves)
                text = RewriteItemReference(text, projectDirectory, oldPath, newPath, directoryMove);

            return text;
        });
    }

    private static WinFormsResourcePublication.Output? PrepareTextRewrite(string path, Func<string, string> rewrite)
    {
        var physicalPath = PathIdentity.Canonical(path);
        var originalBytes = File.ReadAllBytes(physicalPath);
        using var buffer = new MemoryStream(originalBytes, writable: false);
        using var reader = new StreamReader(buffer, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var rewritten = rewrite(text);

        if (rewritten == text) return null;

        var encoding = reader.CurrentEncoding;
        var preamble = encoding.GetPreamble();
        var preambleLength = originalBytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
        // StreamReader can replace undecodable bytes silently. Reject a lossy rewrite
        // so RelocateFile can roll back all form paths with the project still intact.
        if (!originalBytes.AsSpan(preambleLength).SequenceEqual(encoding.GetBytes(text)))
            throw new IOException($"The encoding of '{path}' could not be preserved during the rename.");

        var content = encoding.GetBytes(rewritten);
        var updatedBytes = new byte[preambleLength + content.Length];
        originalBytes.AsSpan(0, preambleLength).CopyTo(updatedBytes);
        content.CopyTo(updatedBytes, preambleLength);
        return new WinFormsResourcePublication.Output(physicalPath, originalBytes, updatedBytes);
    }

    private static string RewriteItemReference(
        string projectText, string directory, string oldPath, string newPath, bool directoryMove,
        string? newProjectDirectory = null)
    {
        var oldItem = Path.GetRelativePath(directory, oldPath).Replace('\\', '/');
        var newItem = Path.GetRelativePath(directory, newPath).Replace('\\', '/');
        var (itemLocations, importLocations, metadataLocations) = FindProjectPathLocations(projectText, directory, oldItem);
        const string pattern = """
            <!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|(?<hintOpen><HintPath\b(?:[^<>"']|"[^"]*"|'[^']*')*>)(?<hint>[^<]*)(?<hintClose></HintPath\s*>)|(?<parent><DependentUpon>\s*)(?<name>[^<]*?)(?<closing>\s*</DependentUpon>)|(?<tag><[\w:.-]+(?:[^<>"']|"[^"]*"|'[^']*')*>)
            """;

        return Regex.Replace(projectText, pattern, match =>
        {
            if (match.Groups["tag"].Success)
            {
                var isImport = importLocations.Contains(match.Index);
                return isImport || itemLocations.Contains(match.Index)
                    ? RewritePathAttributes(match.Value, isImport, RewriteValue)
                    : match.Value;
            }

            var hint = match.Groups["hint"];
            if (hint.Success)
            {
                if (!metadataLocations.Contains(match.Index) || !IsLiteralItem(WebUtility.HtmlDecode(hint.Value))
                    || FindItemEnd(hint.Value, 0) != hint.Length)
                    return match.Value;

                return match.Groups["hintOpen"].Value + RewriteValue(hint.Value) + match.Groups["hintClose"].Value;
            }

            var name = match.Groups["name"];
            if (directoryMove || !name.Success || !metadataLocations.Contains(match.Index)
                || !string.Equals(WebUtility.HtmlDecode(name.Value),
                    Path.GetFileName(oldPath), StringComparison.OrdinalIgnoreCase))
                return match.Value;

            return match.Groups["parent"].Value + SecurityElement.Escape(Path.GetFileName(newPath))
                + match.Groups["closing"].Value;
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        string RewriteValue(string value) =>
            RewriteLiteralItems(value, directory, oldItem, newItem, directoryMove, newProjectDirectory);
    }

    private static (HashSet<int> Items, HashSet<int> Imports, HashSet<int> Metadata) FindProjectPathLocations(
        string projectText, string directory, string oldItem)
    {
        XDocument document;
        try { document = XDocument.Parse(projectText, LoadOptions.SetLineInfo); }
        catch (XmlException exception) { throw new IOException("The project XML could not be read during rename.", exception); }

        var lineStarts = new List<int> { 0 };
        for (var index = 0; index < projectText.Length; index++)
        {
            if (projectText[index] == '\n'
                || (projectText[index] == '\r' && (index + 1 == projectText.Length || projectText[index + 1] != '\n')))
                lineStarts.Add(index + 1);
        }

        var itemLocations = new HashSet<int>();
        var importLocations = new HashSet<int>();
        var metadataLocations = new HashSet<int>();
        var project = document.Root!;
        var projectNamespace = project.Name.Namespace;
        foreach (var import in project.Descendants(projectNamespace + "Import"))
        {
            if (import.Attribute("Sdk") is not null) continue;

            var parent = import.Parent;
            if (parent == project || (parent?.Name == projectNamespace + "ImportGroup" && parent.Parent == project))
                importLocations.Add(OpeningTagOffset(import));
        }

        var oldDirectory = Path.GetDirectoryName(oldItem);
        foreach (var item in document.Descendants(projectNamespace + "ItemGroup").Elements())
        {
            if (item.Name.Namespace != projectNamespace || PackageIdItems.Contains(item.Name.LocalName)) continue;

            var groupOwner = item.Parent?.Parent;
            if (groupOwner?.Name.Namespace != projectNamespace
                || groupOwner.Name.LocalName is not ("Project" or "Target" or "When" or "Otherwise"))
                continue;

            itemLocations.Add(OpeningTagOffset(item));
            if (item.Name == projectNamespace + "Reference")
                foreach (var metadata in item.Elements(projectNamespace + "HintPath"))
                    metadataLocations.Add(OpeningTagOffset(metadata));

            var itemPath = (string?)item.Attribute("Include") ?? (string?)item.Attribute("Update");
            if (itemPath is null || itemPath.Contains(';') || !IsLiteralItem(itemPath)) continue;

            var normalizedItem = NormalizeItemPath(directory, Uri.UnescapeDataString(itemPath));
            if (normalizedItem is null) continue;

            var itemDirectory = Path.GetDirectoryName(normalizedItem);
            if (!string.Equals(itemDirectory, oldDirectory, PathIdentity.Comparison)) continue;

            foreach (var metadata in item.Elements(projectNamespace + "DependentUpon"))
                metadataLocations.Add(OpeningTagOffset(metadata));
        }

        return (itemLocations, importLocations, metadataLocations);

        int OpeningTagOffset(XElement element)
        {
            var line = (IXmlLineInfo)element;
            // XmlReader points to the name after '<', which is where the text match begins.
            return lineStarts[line.LineNumber - 1] + line.LinePosition - 2;
        }
    }

    private static string RewritePathAttributes(
        string tag, bool isImport, Func<string, string> rewriteValue)
    {
        const string pattern = """
            (?<attribute>(?<name>[\w:.-]+)\s*=\s*)(?<quote>["'])(?<item>.*?)\k<quote>
            """;

        return Regex.Replace(tag, pattern, match =>
        {
            var name = match.Groups["name"].Value;
            var value = match.Groups["item"].Value;
            var quote = match.Groups["quote"].Value;
            if (isImport && name.Equals("Condition", StringComparison.OrdinalIgnoreCase))
            {
                var condition = RewriteImportCondition(value, rewriteValue);
                return match.Groups["attribute"].Value + quote + condition + quote;
            }

            var isPathAttribute = isImport
                ? name.Equals("Project", StringComparison.OrdinalIgnoreCase)
                : name.Equals("Include", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Update", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Remove", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Exclude", StringComparison.OrdinalIgnoreCase);
            if (!isPathAttribute) return match.Value;

            return match.Groups["attribute"].Value + quote
                + rewriteValue(value) + quote;
        }, RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    private static string RewriteImportCondition(
        string condition, Func<string, string> rewriteValue)
    {
        // Consume unrelated quoted operands whole so text resembling an Exists call stays untouched.
        const string pattern = """
            (?<![\w:.])Exists\s*\(\s*(?<quote>['"]|&apos;|&quot;)(?<path>(?:(?!\k<quote>).)*)\k<quote>\s*\)|(?<operand>['"]|&apos;|&quot;)(?:(?!\k<operand>).)*\k<operand>
            """;

        return Regex.Replace(condition, pattern, match =>
        {
            var path = match.Groups["path"];
            if (!path.Success || !IsLiteralItem(WebUtility.HtmlDecode(path.Value))
                || FindItemEnd(path.Value, 0) != path.Length)
                return match.Value;

            var pathOffset = path.Index - match.Index;
            return match.Value[..pathOffset] + rewriteValue(path.Value)
                + match.Value[(pathOffset + path.Length)..];
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static string RewriteLiteralItems(
        string value, string directory, string oldItem, string newItem, bool directoryMove, string? newProjectDirectory)
    {
        var result = new StringBuilder(value.Length);
        var start = 0;
        while (start < value.Length)
        {
            var end = FindItemEnd(value, start);
            var token = value[start..end];
            var literal = token.Trim();
            var decoded = WebUtility.HtmlDecode(literal);
            var globSeparator = directoryMove && !HasMsBuildExpression(decoded) ? FindGlobSeparator(literal) : -1;
            var pattern = globSeparator >= 0 ? literal[globSeparator..] : "";
            var path = globSeparator >= 0 ? WebUtility.HtmlDecode(literal[..globSeparator]) : decoded;
            var existing = Uri.UnescapeDataString(path);

            var normalized = IsLiteralItem(path) ? NormalizeItemPath(directory, existing) : null;
            var suffix = "";
            var matches = string.Equals(normalized, oldItem, PathIdentity.Comparison);
            if (directoryMove && normalized?.StartsWith(oldItem + "/", PathIdentity.Comparison) == true)
            {
                matches = true;
                suffix = normalized[oldItem.Length..];
            }

            string? replacement = null;
            if (newProjectDirectory is not null)
                replacement = RebaseMovedProjectPath(existing, normalized, directory, newProjectDirectory,
                    oldItem, newItem);
            else if (matches)
                replacement = RewriteItemPath(existing, directory, oldItem, newItem + suffix, directoryMove);
            if (replacement is not null)
            {
                var leading = token.Length - token.TrimStart().Length;
                if (pattern.StartsWith('\\')) replacement = replacement.Replace('/', '\\');

                result.Append(token.AsSpan(0, leading));
                result.Append(SecurityElement.Escape(EscapeMsBuildItem(replacement)));
                result.Append(pattern);
                result.Append(token.AsSpan(leading + literal.Length));
            }
            else
            {
                result.Append(token);
            }

            if (end < value.Length) result.Append(';');
            start = end + 1;
        }

        return result.ToString();
    }

    private static string? RebaseMovedProjectPath(
        string existing, string? normalized, string originalDirectory, string newDirectory,
        string oldRoot, string newRoot)
    {
        if (normalized is null) return null;

        var absolute = Path.GetFullPath(normalized, originalDirectory);
        var originalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldRoot, originalDirectory));
        var destinationRoot = Path.GetFullPath(newRoot, originalDirectory);
        var originalPrefix = originalRoot + Path.DirectorySeparatorChar;
        if (absolute.StartsWith(originalPrefix, PathIdentity.Comparison))
            absolute = Path.Combine(destinationRoot, absolute[originalPrefix.Length..]);
        else if (string.Equals(absolute, originalRoot, PathIdentity.Comparison))
            absolute = destinationRoot;

        if (Path.GetFullPath(existing.Replace('\\', '/'), newDirectory) == absolute) return null;

        var replacement = Path.IsPathFullyQualified(existing.Replace('\\', '/'))
            ? absolute
            : Path.GetRelativePath(newDirectory, absolute);
        return existing.Contains('\\') ? replacement.Replace('/', '\\') : replacement.Replace('\\', '/');
    }

    private static string? NormalizeItemPath(string directory, string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        var normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(normalized) && !Path.IsPathFullyQualified(normalized)) return null;

        try
        {
            var fullPath = Path.GetFullPath(normalized, directory);
            return Path.GetRelativePath(directory, fullPath).Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string RewriteItemPath(
        string existing, string directory, string oldItem, string newItem, bool directoryMove)
    {
        if (!directoryMove
            && string.Equals(Path.GetDirectoryName(oldItem), Path.GetDirectoryName(newItem), PathIdentity.Comparison))
        {
            // A rename within the folder can keep the author's path prefix.
            var separator = Math.Max(existing.LastIndexOf('/'), existing.LastIndexOf('\\'));
            return existing[..(separator + 1)] + Path.GetFileName(newItem);
        }

        var target = Path.IsPathFullyQualified(existing.Replace('\\', '/'))
            ? Path.GetFullPath(newItem, directory)
            : newItem;
        return existing.Contains('\\') ? target.Replace('/', '\\') : target.Replace('\\', '/');
    }

    private static bool IsLiteralItem(string item) =>
        !HasMsBuildExpression(item) && item.IndexOfAny(['*', '?']) < 0;

    private static bool HasMsBuildExpression(string item) =>
        item.Contains("$(", StringComparison.Ordinal)
        || item.Contains("@(", StringComparison.Ordinal)
        || item.Contains("%(", StringComparison.Ordinal);

    private static int FindGlobSeparator(string item)
    {
        var wildcard = item.IndexOfAny(['*', '?']);
        return wildcard < 0 ? -1 : item.LastIndexOfAny(['/', '\\'], wildcard);
    }

    private static int FindItemEnd(string value, int start)
    {
        var expressionDepth = 0;
        var quote = '\0';

        for (var index = start; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '&')
            {
                var entityEnd = value.IndexOf(';', index + 1);
                if (entityEnd >= 0)
                {
                    var entity = WebUtility.HtmlDecode(value[index..(entityEnd + 1)]);
                    index = entityEnd;
                    if (expressionDepth == 0 || entity is not ("'" or "\""))
                        continue;

                    character = entity[0];
                }
            }

            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
                continue;
            }

            if (expressionDepth > 0)
            {
                if (character is '\'' or '"') quote = character;
                if (character == '(') expressionDepth++;
                if (character == ')') expressionDepth--;
                continue;
            }

            if (character == ';') return index;
            if ((character is '$' or '@' or '%') && index + 1 < value.Length && value[index + 1] == '(')
            {
                expressionDepth++;
                index++;
            }
        }

        return value.Length;
    }

    private static string EscapeMsBuildItem(string path)
    {
        var escaped = new StringBuilder(path.Length);
        foreach (var character in path)
        {
            if (character is '%' or '$' or '@' or '(' or ')' or '\'' or ';' or '?' or '*')
                escaped.Append('%').Append(((int)character).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            else
                escaped.Append(character);
        }
        return escaped.ToString();
    }

    /// <summary>
    /// The nearest .vbproj or .csproj at or above the file's folder.
    ///
    /// Shared with <see cref="Basalt.Workspace.WinFormsProjectResources"/>, which uses the
    /// same lookup to find the .vbproj a WinForms designer form belongs to.
    /// </summary>
    public static string? ProjectContaining(string filePath) => ProjectContaining(filePath, candidates: null);

    /// <summary>Finds the nearest project belonging to the supplied project set.</summary>
    public static string? ProjectContaining(string filePath, IReadOnlySet<string>? candidates)
    {
        for (var directory = Path.GetDirectoryName(filePath);
             !string.IsNullOrEmpty(directory);
             directory = Path.GetDirectoryName(directory))
        {
            // A headless test's document path is often a bare file name with no real
            // folder on disk; nothing to find above it, and EnumerateFiles would throw.
            if (!Directory.Exists(directory)) continue;

            var project = Directory.EnumerateFiles(directory, "*.vbproj")
                .Concat(Directory.EnumerateFiles(directory, "*.csproj"))
                .FirstOrDefault(path => candidates is null || candidates.Contains(path));

            if (project is not null) return project;
        }

        return null;
    }

    /// <summary>Deletes a file, or an entire folder and everything in it.</summary>
    public static void Delete(string path, bool isDirectory)
    {
        if (isDirectory) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    /// <summary>
    /// Where a path that used to be under <paramref name="oldFolder"/> now
    /// is, after that folder was renamed or moved to
    /// <paramref name="newFolder"/>.
    /// </summary>
    public static string Retarget(string path, string oldFolder, string newFolder)
    {
        if (string.Equals(path, oldFolder, StringComparison.Ordinal)) return newFolder;

        var relative = Path.GetRelativePath(oldFolder, path);
        return Path.Combine(newFolder, relative);
    }

    /// <summary>On Windows and macOS paths are case-insensitive, on Linux they are not.</summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}
