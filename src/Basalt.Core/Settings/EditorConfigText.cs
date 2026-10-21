using System.Text;

namespace Basalt.Core.Settings;

/// <summary>What exporting did to one key of an .editorconfig.</summary>
public enum EditorConfigChangeKind { Added, Updated, Removed, Unchanged }

/// <param name="Key">The .editorconfig key.</param>
/// <param name="OldValue">What the file said before, or null when the key was not in the section.</param>
/// <param name="NewValue">What the file says after; empty for a key that was removed.</param>
public sealed record EditorConfigChange(
    string Key, string? OldValue, string NewValue, EditorConfigChangeKind Kind);

/// <summary>The text of an .editorconfig after export, and what was done to it.</summary>
public sealed record EditorConfigMerge(string Text, IReadOnlyList<EditorConfigChange> Changes)
{
    /// <summary>Whether writing the file would change anything.</summary>
    public bool HasChanges => Changes.Any(change => change.Kind != EditorConfigChangeKind.Unchanged);
}

/// <summary>
/// Writes chosen options into an existing .editorconfig without disturbing the rest.
///
/// The file is edited line by line rather than parsed and written back: a team
/// keeps comments, section order, its own spacing and keys this IDE has never
/// heard of in these files, and a round trip through a model would lose them.
/// </summary>
public static class EditorConfigText
{
    private const string NewFileHeader = "# Code style written by Basalt. Edit freely; the IDE settings are only defaults.";

    /// <summary>
    /// Sets each pair in the section, adding the section when the file has none.
    ///
    /// A key the section already has keeps its place and its own spelling and
    /// only changes its value; a new key goes after the section's last setting.
    /// </summary>
    /// <param name="retired">
    /// Keys an earlier export wrote that the settings no longer ask for, such as a naming rule
    /// turned off. They are taken out of the section; no other key is ever removed.
    /// </param>
    /// <param name="startsTree">
    /// Whether a file created here says "root = true". Only the outermost .editorconfig should:
    /// in a repository that has one above, the line would cut it off for Visual Studio, Rider and
    /// the build. An existing file keeps whatever it says.
    /// </param>
    public static EditorConfigMerge Merge(
        string? existing, string section, IReadOnlyList<KeyValuePair<string, string>> pairs,
        IReadOnlyCollection<string>? retired = null, bool startsTree = true)
    {
        if (string.IsNullOrEmpty(existing)) return CreateNew(section, pairs, startsTree);

        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var endsWithNewline = existing.EndsWith('\n');
        var lines = existing.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

        // Splitting a text that ends with a newline leaves one empty element no line owns.
        if (endsWithNewline) lines.RemoveAt(lines.Count - 1);

        var changes = new List<EditorConfigChange>();
        var sectionStart = FindSection(lines, section);

        if (sectionStart < 0)
        {
            AppendSection(lines, section, pairs, changes);
        }
        else
        {
            foreach (var pair in pairs) SetInSection(lines, sectionStart, pair, changes);

            foreach (var key in retired ?? []) RemoveFromSection(lines, sectionStart, key, changes);
        }

        // A file that lacked a final newline keeps lacking it unless we appended past its last line.
        var appendedPastEnd = sectionStart < 0;
        var text = string.Join(newline, lines) + (endsWithNewline || appendedPastEnd ? newline : "");

        return new EditorConfigMerge(text, changes);
    }

    /// <summary>The value a key has in a section, or null when it is not there. An empty section name means the lines before the first section.</summary>
    public static string? ValueIn(string text, string section, string key)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var start = section.Length == 0 ? -1 : FindSection(lines, section);

        if (start < 0 && section.Length > 0) return null;

        for (var index = start + 1; index < lines.Count && !IsSectionHeader(lines[index]); index++)
        {
            if (TryReadSetting(lines[index], out var name, out var value)
                && string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>Reads a file the way it was written: BOM-less text, whatever its line endings.</summary>
    public static string? ReadFile(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// Writes the file back, keeping a byte order mark the file had: dropping it
    /// would show as a change on the first line in every diff.
    /// </summary>
    public static void WriteFile(string path, string text)
    {
        var hadBom = false;

        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            var header = new byte[3];
            hadBom = stream.Read(header, 0, 3) == 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF;
        }

        File.WriteAllText(path, text, new UTF8Encoding(hadBom));
    }

    /// <summary>Whether an .editorconfig sits in a folder above the given one, which a new file there must not cut off.</summary>
    public static bool HasParentFile(string directory)
    {
        for (var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
             parent is not null;
             parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(Path.Combine(parent, ".editorconfig"))) return true;
        }

        return false;
    }

    private static EditorConfigMerge CreateNew(
        string section, IReadOnlyList<KeyValuePair<string, string>> pairs, bool startsTree)
    {
        var lines = new List<string> { NewFileHeader };

        if (startsTree) lines.Add("root = true");

        lines.AddRange(["", section]);
        var changes = new List<EditorConfigChange>();

        foreach (var pair in pairs)
        {
            lines.Add($"{pair.Key} = {pair.Value}");
            changes.Add(new EditorConfigChange(pair.Key, null, pair.Value, EditorConfigChangeKind.Added));
        }

        return new EditorConfigMerge(string.Join('\n', lines) + "\n", changes);
    }

    private static void AppendSection(
        List<string> lines, string section, IReadOnlyList<KeyValuePair<string, string>> pairs,
        List<EditorConfigChange> changes)
    {
        if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");

        lines.Add(section);

        foreach (var pair in pairs)
        {
            lines.Add($"{pair.Key} = {pair.Value}");
            changes.Add(new EditorConfigChange(pair.Key, null, pair.Value, EditorConfigChangeKind.Added));
        }
    }

    private static void SetInSection(
        List<string> lines, int sectionStart, KeyValuePair<string, string> pair, List<EditorConfigChange> changes)
    {
        var lastSetting = sectionStart;
        var end = lines.Count;

        for (var index = sectionStart + 1; index < lines.Count; index++)
        {
            if (IsSectionHeader(lines[index]))
            {
                end = index;
                break;
            }

            if (!TryReadSetting(lines[index], out var name, out var value)) continue;

            lastSetting = index;

            if (!string.Equals(name, pair.Key, StringComparison.OrdinalIgnoreCase)) continue;

            if (string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                changes.Add(new EditorConfigChange(pair.Key, value, pair.Value, EditorConfigChangeKind.Unchanged));
                return;
            }

            // The key's own spelling and indentation stay; only the value moves.
            var equals = lines[index].IndexOf('=');
            lines[index] = lines[index][..(equals + 1)] + " " + pair.Value;
            changes.Add(new EditorConfigChange(pair.Key, value, pair.Value, EditorConfigChangeKind.Updated));
            return;
        }

        lines.Insert(Math.Min(lastSetting + 1, end), $"{pair.Key} = {pair.Value}");
        changes.Add(new EditorConfigChange(pair.Key, null, pair.Value, EditorConfigChangeKind.Added));
    }

    private static void RemoveFromSection(
        List<string> lines, int sectionStart, string key, List<EditorConfigChange> changes)
    {
        for (var index = sectionStart + 1; index < lines.Count && !IsSectionHeader(lines[index]); index++)
        {
            if (!TryReadSetting(lines[index], out var name, out var value)
                || !string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lines.RemoveAt(index);
            changes.Add(new EditorConfigChange(key, value, "", EditorConfigChangeKind.Removed));
            return;
        }
    }

    private static int FindSection(List<string> lines, string section)
    {
        for (var index = 0; index < lines.Count; index++)
        {
            if (IsSectionHeader(lines[index])
                && string.Equals(lines[index].Trim(), section, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsSectionHeader(string line)
    {
        var trimmed = line.Trim();

        return trimmed.StartsWith('[') && trimmed.EndsWith(']');
    }

    private static bool TryReadSetting(string line, out string key, out string value)
    {
        key = value = "";

        var trimmed = line.Trim();

        if (trimmed.Length == 0 || trimmed[0] is '#' or ';' or '[') return false;

        var equals = trimmed.IndexOf('=');

        if (equals <= 0) return false;

        key = trimmed[..equals].Trim();
        value = trimmed[(equals + 1)..].Trim();

        return true;
    }
}
