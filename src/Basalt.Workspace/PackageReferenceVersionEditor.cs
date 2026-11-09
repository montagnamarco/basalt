using System.Xml;
using System.Xml.Linq;

namespace Basalt.Workspace;

/// <summary>Signals that a package reference cannot be safely updated from its project text.</summary>
public sealed class PackageReferenceEditException : InvalidOperationException
{
    internal PackageReferenceEditException() : base("The package reference version cannot be updated safely.")
    {
    }
}

internal static class PackageReferenceVersionEditor
{
    internal static IReadOnlyList<ProjectReferenceEditor.PackageEntry>? Read(string xml)
    {
        var document = Parse(xml);
        if (document is null) return null;
        if (!IsSupportedProject(document)) return [];
        return [.. PackageItems(document)
            .Where(IsProjectItem)
            .Select(item => (Item: item, Id: ItemId(item)))
            .Where(item => item.Id.Length != 0)
            .Select(item => new ProjectReferenceEditor.PackageEntry(item.Id, DisplayVersion(item.Item)))];
    }

    internal static (bool Found, string Text) Update(string xml, string id, string version)
    {
        var document = Parse(xml) ?? throw new PackageReferenceEditException();
        if (!IsSupportedProject(document) || !IsLiteral(version) || version.Any(char.IsControl))
            throw new PackageReferenceEditException();
        try { XmlConvert.VerifyXmlChars(version); }
        catch (XmlException) { throw new PackageReferenceEditException(); }
        var items = PackageItems(document).ToArray();
        EnsureSelectorsAreSafe(items, id);
        var matches = items.Where(item =>
            string.Equals(ItemId(item), id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return (false, xml);
        if (matches.Length != 1) throw new PackageReferenceEditException();
        var item = matches[0];
        if (!IsProjectItem(item) || Attribute(item, "Include") is null || Attribute(item, "Update") is not null
            || item.AncestorsAndSelf().Any(element => Attribute(element, "Condition") is not null
                || element.Name.LocalName is "Choose" or "When" or "Otherwise" or "Target"))
            throw new PackageReferenceEditException();

        var versionAttributes = item.Attributes().Where(attribute =>
            string.Equals(attribute.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase)).ToArray();
        var versionElements = item.Elements().Where(element =>
            string.Equals(element.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (versionAttributes.Length + versionElements.Length != 1
            || versionAttributes.Any(attribute => attribute.Name.Namespace != XNamespace.None)
            || versionElements.Any(element => element.Name.Namespace != item.Name.Namespace))
            throw new PackageReferenceEditException();
        if (versionAttributes.Length == 1)
            return (true, ReplaceAttribute(xml, versionAttributes[0], version));
        return (true, ReplaceElement(xml, versionElements[0], version));
    }

    internal static (int Start, int End)? IsolatedRemovalLines(string xml, string id)
    {
        var document = Parse(xml) ?? throw new PackageReferenceEditException();
        if (!IsSupportedProject(document)) throw new PackageReferenceEditException();
        var items = PackageItems(document).ToArray();
        EnsureSelectorsAreSafe(items, id);
        var matches = items.Where(item => string.Equals(ItemId(item), id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1) throw new PackageReferenceEditException();
        var item = matches[0];
        if (!IsProjectItem(item) || Attribute(item, "Include") is null || Attribute(item, "Update") is not null
            || item.AncestorsAndSelf().Any(element => Attribute(element, "Condition") is not null
                || element.Name.LocalName is "Choose" or "When" or "Otherwise" or "Target"))
            throw new PackageReferenceEditException();
        if (item.DescendantNodes().Any(node => node is XComment or XCData or XProcessingInstruction)
            || item.Descendants().Any(element => element.Name == item.Name))
            throw new PackageReferenceEditException();

        var withoutCrLf = xml.Replace("\r\n", "", StringComparison.Ordinal);
        if (withoutCrLf.Contains('\r') || (xml.Contains("\r\n", StringComparison.Ordinal) && withoutCrLf.Contains('\n')))
            throw new PackageReferenceEditException();
        if (item is not IXmlLineInfo info || !info.HasLineInfo()) throw new PackageReferenceEditException();
        var lines = xml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = info.LineNumber - 1;
        if (start < 0 || start >= lines.Length) throw new PackageReferenceEditException();
        var line = lines[start];
        var opening = line.TrimStart();
        if (!opening.StartsWith("<PackageReference", StringComparison.Ordinal))
            throw new PackageReferenceEditException();
        var openingEnd = FindTagEnd(opening);
        if (openingEnd < 0 || !string.IsNullOrWhiteSpace(opening[(openingEnd + 1)..]))
            throw new PackageReferenceEditException();
        if (item.IsEmpty) return (start, start);
        for (var index = start + 1; index < lines.Length; index++)
        {
            if (!lines[index].Contains("</PackageReference>", StringComparison.Ordinal)) continue;
            if (lines[index].Trim() != "</PackageReference>") throw new PackageReferenceEditException();
            return (start, index);
        }
        throw new PackageReferenceEditException();
    }

    private static int FindTagEnd(string text)
    {
        char quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
            }
            else if (character is '\'' or '"') quote = character;
            else if (character == '>') return index;
        }
        return -1;
    }

    private static void EnsureSelectorsAreSafe(XElement[] items, string id)
    {
        foreach (var candidate in items)
        {
            var selectors = candidate.Attributes().Where(attribute => IsSelector(attribute.Name.LocalName)).ToArray();
            if (selectors.GroupBy(attribute => attribute.Name.LocalName, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1))
                throw new PackageReferenceEditException();
            foreach (var attribute in selectors)
            {
                var selector = attribute.Value;
                if (selector.Contains("$(", StringComparison.Ordinal) || selector.Contains("@(", StringComparison.Ordinal)
                    || selector.Contains("%(", StringComparison.Ordinal) || selector.Contains(';')
                    || selector.Contains('*') || selector.Contains('?') || selector.Contains('%'))
                    throw new PackageReferenceEditException();
                if ((attribute.Name.LocalName.Equals("Remove", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.LocalName.Equals("Exclude", StringComparison.OrdinalIgnoreCase))
                    && string.Equals(selector, id, StringComparison.OrdinalIgnoreCase))
                    throw new PackageReferenceEditException();
            }
        }
    }

    private static XDocument? Parse(string xml)
    {
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool IsSupportedProject(XDocument document) => document.Root is { } root
        && root.Name.LocalName == "Project"
        && (root.Name.Namespace == XNamespace.None || root.Name.NamespaceName == "http://schemas.microsoft.com/developer/msbuild/2003");

    private static IEnumerable<XElement> PackageItems(XDocument document) => document.Descendants()
        .Where(element => element.Name.LocalName == "PackageReference"
            && element.Name.Namespace == document.Root!.Name.Namespace
            && element.Parent?.Name.LocalName == "ItemGroup"
            && element.Parent.Name.Namespace == document.Root.Name.Namespace);

    private static bool IsProjectItem(XElement item)
    {
        var root = item.Document?.Root;
        var current = item.Parent;
        if (root is null || current is null) return false;
        while (current != root)
        {
            if (current.Name.Namespace != root.Name.Namespace || current.Parent is null) return false;
            var parentName = current.Parent.Name.LocalName;
            var valid = current.Name.LocalName switch
            {
                "ItemGroup" => current.Parent == root || parentName is "When" or "Otherwise",
                "When" or "Otherwise" => parentName == "Choose",
                "Choose" => current.Parent == root || parentName is "When" or "Otherwise",
                _ => false
            };
            if (!valid) return false;
            current = current.Parent;
        }
        return true;
    }

    private static bool IsSelector(string name) => name.Equals("Include", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Update", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Remove", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Exclude", StringComparison.OrdinalIgnoreCase);

    private static XAttribute? Attribute(XElement element, string name) => element.Attributes()
        .FirstOrDefault(attribute => attribute.Name.Namespace == XNamespace.None
            && string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));

    private static string ItemId(XElement item) => Attribute(item, "Include")?.Value ?? Attribute(item, "Update")?.Value ?? "";

    private static string DisplayVersion(XElement item)
    {
        var attributes = item.Attributes().Where(attribute =>
            string.Equals(attribute.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase)).ToArray();
        var elements = item.Elements().Where(element =>
            string.Equals(element.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (attributes.Length + elements.Length != 1
            || attributes.Any(attribute => attribute.Name.Namespace != XNamespace.None)
            || elements.Any(element => element.Name.Namespace != item.Name.Namespace)) return "";
        return attributes.Length == 1 ? attributes[0].Value : elements[0].Value.Trim();
    }

    private static string ReplaceAttribute(string xml, XAttribute attribute, string version)
    {
        if (!IsLiteral(attribute.Value)) throw new PackageReferenceEditException();
        var start = Offset(xml, attribute);
        var equals = xml.IndexOf('=', start);
        if (equals < 0) throw new PackageReferenceEditException();
        var quote = equals + 1;
        while (quote < xml.Length && char.IsWhiteSpace(xml[quote])) quote++;
        if (quote >= xml.Length || xml[quote] is not ('\'' or '"')) throw new PackageReferenceEditException();
        var end = xml.IndexOf(xml[quote], quote + 1);
        if (end < 0) throw new PackageReferenceEditException();
        if (attribute.Value == version) return xml;
        return xml[..(quote + 1)] + Escape(version) + xml[end..];
    }

    private static string ReplaceElement(string xml, XElement element, string version)
    {
        if (element.HasAttributes || element.Nodes().Count() != 1
            || element.FirstNode is not XText text || text is XCData || !IsLiteral(text.Value.Trim()))
            throw new PackageReferenceEditException();
        if (text.Value.Trim() == version) return xml;
        var position = Offset(xml, element);
        var open = position > 0 && xml[position - 1] == '<' ? position - 1 : position;
        if (open >= xml.Length || xml[open] != '<') throw new PackageReferenceEditException();
        var nameEnd = open + 1;
        while (nameEnd < xml.Length && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '>') nameEnd++;
        var name = xml[(open + 1)..nameEnd];
        var openingEnd = xml.IndexOf('>', nameEnd);
        if (openingEnd < 0) throw new PackageReferenceEditException();
        var closing = xml.IndexOf("</" + name + ">", openingEnd + 1, StringComparison.Ordinal);
        if (closing < 0) throw new PackageReferenceEditException();
        var contentStart = openingEnd + 1;
        var contentEnd = closing;
        while (contentStart < contentEnd && char.IsWhiteSpace(xml[contentStart])) contentStart++;
        while (contentEnd > contentStart && char.IsWhiteSpace(xml[contentEnd - 1])) contentEnd--;
        return xml[..contentStart] + Escape(version) + xml[contentEnd..];
    }

    private static bool IsLiteral(string value) => !string.IsNullOrWhiteSpace(value)
        && !value.Contains("$(", StringComparison.Ordinal)
        && !value.Contains("@(", StringComparison.Ordinal)
        && !value.Contains("%(", StringComparison.Ordinal);

    private static int Offset(string text, XObject node)
    {
        if (node is not IXmlLineInfo info || !info.HasLineInfo()) throw new PackageReferenceEditException();
        var line = 1;
        var position = 0;
        while (line < info.LineNumber && position < text.Length)
        {
            if (text[position] == '\r')
            {
                position++;
                if (position < text.Length && text[position] == '\n') position++;
                line++;
            }
            else if (text[position++] == '\n')
            {
                line++;
            }
        }
        if (line != info.LineNumber) throw new PackageReferenceEditException();
        var offset = position + info.LinePosition - 1;
        if (offset < 0 || offset >= text.Length) throw new PackageReferenceEditException();
        return offset;
    }

    private static string Escape(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("'", "&apos;", StringComparison.Ordinal);
}
