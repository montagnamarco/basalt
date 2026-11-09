using System.Reflection;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Basalt.Workspace;

/// <summary>Updates recognized defaults in existing standard application settings sections.</summary>
public static class VisualBasicSettingsConfig
{
    /// <summary>Prepares configuration text for a verified settings class without writing a file.</summary>
    public static string Update(string settingsXml, string designerText, string configText, string verifiedClassGroupName)
        => UpdatePair(settingsXml, designerText, configText, verifiedClassGroupName).ConfigText;

    /// <summary>Prepares the designer and configuration from one validated settings model.</summary>
    public static (string DesignerText, string ConfigText) UpdatePair(
        string settingsXml, string designerText, string configText, string verifiedClassGroupName)
    {
        if (string.IsNullOrWhiteSpace(verifiedClassGroupName)) throw Unsupported();
        var model = VisualBasicSettingsDesigner.ReadConfigurationModel(settingsXml, designerText);
        foreach (var name in model.Current.Keys)
        {
            var oldName = model.Previous.Keys.FirstOrDefault(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
            if (oldName is not null && !string.Equals(oldName, name, StringComparison.Ordinal)) throw Unsupported();
        }
        var sectionName = XmlConvert.EncodeLocalName(verifiedClassGroupName);
        var document = ParseDocument(configText);
        var root = document.Root;
        if (root?.Name != "configuration" || root.HasAttributes
            || root.Descendants().Any(element => element.Name.LocalName == "location")
            || root.DescendantsAndSelf().Attributes().Any(attribute =>
                attribute.Name.LocalName is "configSource" or "configProtectionProvider"))
            throw Unsupported();

        var sections = root.Elements("configSections").ToArray();
        if (sections.Length != 1) throw Unsupported();
        var spans = ReadElementSpans(configText);
        var edits = new List<TextEdit>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in new[] { "User", "Application" })
        {
            var relevant = model.Current.Values.Any(setting => setting.Scope == scope)
                || model.Previous.Values.Any(setting => setting.Scope == scope);
            if (!relevant) continue;
            var groupName = scope == "User" ? "userSettings" : "applicationSettings";
            var groupType = scope == "User" ? "System.Configuration.UserSettingsGroup" : "System.Configuration.ApplicationSettingsGroup";
            var group = Unique(sections[0].Elements("sectionGroup").Where(element => (string?)element.Attribute("name") == groupName));
            if (group is null || !OnlyAttributes(group, "name", "type") || !StandardType((string?)group.Attribute("type"), groupType))
                throw Unsupported();
            if (group.Elements().Any(element => element.Name != "section")) throw Unsupported();
            var declaration = Unique(group.Elements("section").Where(element => (string?)element.Attribute("name") == sectionName));
            if (declaration is null || !OnlyAttributes(declaration, "name", "type", "allowExeDefinition", "requirePermission")
                || !StandardType((string?)declaration.Attribute("type"), "System.Configuration.ClientSettingsSection")
                || (string?)declaration.Attribute("allowExeDefinition") is not (null or "MachineToLocalUser")
                || (string?)declaration.Attribute("requirePermission") is not (null or "false")) throw Unsupported();

            var bodyGroup = Unique(root.Elements(groupName));
            if (bodyGroup is null || bodyGroup.HasAttributes) throw Unsupported();
            var section = Unique(bodyGroup.Elements(sectionName));
            if (section is null || section.HasAttributes) throw Unsupported();
            UpdateSection(section, scope, model.Current, model.Previous, spans, configText, usedNames, edits);
        }

        var updated = new StringBuilder(configText);
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
        {
            updated.Remove(edit.Start, edit.Length);
            updated.Insert(edit.Start, edit.Replacement);
        }
        var result = updated.ToString();
        _ = ParseDocument(result);
        return (model.UpdatedDesigner, result);
    }

    private static void UpdateSection(XElement section, string scope,
        IReadOnlyDictionary<string, VisualBasicSettingsDesigner.Setting> current,
        IReadOnlyDictionary<string, VisualBasicSettingsDesigner.Setting> previous,
        IReadOnlyDictionary<(int Line, int Column), ElementSpan> spans, string source,
        HashSet<string> usedNames, List<TextEdit> edits)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in section.Elements())
        {
            if (element.Name != "setting") throw Unsupported();
            var name = (string?)element.Attribute("name");
            if (string.IsNullOrEmpty(name) || !usedNames.Add(name)) throw Unsupported();
            if (!previous.TryGetValue(name, out var old) || old.Scope != scope)
            {
                if (current.ContainsKey(name)) throw Unsupported();
                continue;
            }
            var oldName = previous.Keys.First(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
            if (!string.Equals(oldName, name, StringComparison.Ordinal)) throw Unsupported();
            if (!OnlyAttributes(element, "name", "serializeAs") || (string?)element.Attribute("serializeAs") != "String")
                throw Unsupported();
            var values = element.Elements("value").ToArray();
            if (values.Length != 1 || element.Elements().Count() != 1 || values[0].HasAttributes
                || values[0].Nodes().Any(node => node is not XText)) throw Unsupported();
            if (element.Nodes().Any(node => node is XComment or XProcessingInstruction)) throw Unsupported();
            if (element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value))) throw Unsupported();
            if (!current.TryGetValue(name, out var replacement) || replacement.Scope != scope)
            {
                var span = SpanOf(element, spans);
                edits.Add(new TextEdit(span.Start, span.Length, ""));
                continue;
            }
            found.Add(name);
            var valueSpan = SpanOf(values[0], spans);
            var escaped = EscapeValue(replacement.Default);
            if (valueSpan.Empty)
                edits.Add(new TextEdit(valueSpan.Start, valueSpan.Length, "<value>" + escaped + "</value>"));
            else
                edits.Add(new TextEdit(valueSpan.InnerStart, valueSpan.InnerLength, escaped));
        }

        var additions = current.Where(pair => pair.Value.Scope == scope && !found.Contains(pair.Key)).ToArray();
        if (additions.Length == 0) return;
        var sectionSpan = SpanOf(section, spans);
        if (sectionSpan.Empty) throw Unsupported();
        var newline = "\n";
        if (source.Contains("\r\n", StringComparison.Ordinal)) newline = "\r\n";
        else if (!source.Contains('\n') && source.Contains('\r')) newline = "\r";
        var addition = string.Concat(additions.Select(pair =>
            newline + "    <setting name=\"" + EscapeAttribute(pair.Key) + "\" serializeAs=\"String\">"
                + newline + "      <value>" + EscapeValue(pair.Value.Default) + "</value>"
                + newline + "    </setting>"));
        edits.Add(new TextEdit(sectionSpan.InnerEnd, 0, addition));
    }

    private static XDocument ParseDocument(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    }

    private static Dictionary<(int Line, int Column), ElementSpan> ReadElementSpans(string source)
    {
        var starts = new List<int> { 0 };
        for (var index = 0; index < source.Length; index++)
        {
            if (source[index] == '\r')
            {
                if (index + 1 < source.Length && source[index + 1] == '\n') index++;
                starts.Add(index + 1);
            }
            else if (source[index] == '\n') starts.Add(index + 1);
        }
        using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var spans = new Dictionary<(int, int), ElementSpan>();
        var stack = new Stack<PendingElement>();
        while (reader.Read())
        {
            var line = (IXmlLineInfo)reader;
            if (reader.NodeType == XmlNodeType.Element)
            {
                var offset = starts[line.LineNumber - 1] + line.LinePosition - 1;
                var start = offset - 1;
                if (start < 0 || source[start] != '<') throw Unsupported();
                var end = TagEnd(source, offset);
                var pending = new PendingElement((line.LineNumber, line.LinePosition), start, end + 1);
                if (reader.IsEmptyElement)
                    spans.Add(pending.Key, new ElementSpan(start, end + 1, end + 1, end + 1, true));
                else
                    stack.Push(pending);
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                var offset = starts[line.LineNumber - 1] + line.LinePosition - 1;
                var closeStart = offset - 2;
                if (closeStart < 0 || source.Substring(closeStart, 2) != "</") throw Unsupported();
                var end = TagEnd(source, offset);
                var pending = stack.Pop();
                spans.Add(pending.Key, new ElementSpan(pending.Start, pending.InnerStart, closeStart, end + 1, false));
            }
        }
        if (stack.Count != 0) throw Unsupported();
        return spans;
    }

    private static int TagEnd(string source, int start)
    {
        var quote = '\0';
        for (var index = start; index < source.Length; index++)
        {
            var character = source[index];
            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
            }
            else if (character is '\'' or '"') quote = character;
            else if (character == '>') return index;
        }
        throw Unsupported();
    }

    private static ElementSpan SpanOf(XElement element, IReadOnlyDictionary<(int Line, int Column), ElementSpan> spans)
    {
        var line = (IXmlLineInfo)element;
        if (!line.HasLineInfo() || !spans.TryGetValue((line.LineNumber, line.LinePosition), out var span)) throw Unsupported();
        return span;
    }

    private static bool StandardType(string? typeName, string expectedType)
    {
        if (typeName is null) return false;
        var comma = typeName.IndexOf(',');
        if (comma < 0 || typeName[..comma].Trim() != expectedType) return false;
        try
        {
            var assembly = new AssemblyName(typeName[(comma + 1)..].Trim());
            if (assembly.Name is not ("System" or "System.Configuration.ConfigurationManager")) return false;
            var token = assembly.GetPublicKeyToken();
            if (token is null || token.Length == 0) return true;
            var expected = assembly.Name == "System" ? "b77a5c561934e089" : "cc7b13ffcd2ddd51";
            return Convert.ToHexStringLower(token) == expected;
        }
        catch (Exception exception) when (exception is ArgumentException or FileLoadException)
        {
            return false;
        }
    }

    private static string EscapeValue(string value)
    {
        var builder = new StringBuilder();
        using var writer = XmlWriter.Create(builder, new XmlWriterSettings { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Fragment, NewLineHandling = NewLineHandling.Entitize });
        writer.WriteString(value);
        writer.Flush();
        return builder.ToString();
    }

    private static string EscapeAttribute(string value) => EscapeValue(value).Replace("\"", "&quot;", StringComparison.Ordinal);
    private static bool OnlyAttributes(XElement element, params string[] names) =>
        element.Attributes().All(attribute => !attribute.IsNamespaceDeclaration && names.Contains(attribute.Name.ToString(), StringComparer.Ordinal));
    private static XElement? Unique(IEnumerable<XElement> elements)
    {
        var matches = elements.ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static InvalidDataException Unsupported() => new("The application settings configuration is not supported.");
    private sealed record TextEdit(int Start, int Length, string Replacement);
    private sealed record PendingElement((int Line, int Column) Key, int Start, int InnerStart);
    private sealed record ElementSpan(int Start, int InnerStart, int InnerEnd, int End, bool Empty)
    {
        public int Length => End - Start;
        public int InnerLength => InnerEnd - InnerStart;
    }
}
