using System.Xml.Linq;
using System.Globalization;
using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace;

/// <summary>Updates standard generated settings properties without rewriting their containing class.</summary>
public static partial class VisualBasicSettingsDesigner
{
    /// <summary>Rejects conditional source that could hide a conflicting setting member.</summary>
    public static bool ConditionalSourceIsSafe(string source, string settingsXml)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ReadSettings(settingsXml).Keys)
        {
            names.Add(name);
            names.Add("get_" + name);
            names.Add("set_" + name);
        }

        var root = VisualBasicSyntaxTree.ParseText(source).GetRoot();
        var trivia = root.DescendantTrivia(descendIntoTrivia: true).ToArray();
        var conditional = trivia.Any(item => item.IsKind(SyntaxKind.DisabledTextTrivia)
            || item.GetStructure()?.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElseIfDirectiveTrivia
                or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia);
        if (!conditional) return true;
        if (root.ContainsDiagnostics) return false;
        if (root.DescendantTokens(descendIntoTrivia: true).Any(token =>
            token.IsKind(SyntaxKind.IdentifierToken) && names.Contains(token.ValueText))) return false;

        foreach (var item in trivia.Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            // Lex disabled text with the same VB parser, irrespective of its enclosing syntax context.
            var tokens = SyntaxFactory.ParseTokens(item.ToString()).ToArray();
            if (tokens.Any(token => token.ContainsDiagnostics
                || token.IsKind(SyntaxKind.IdentifierToken) && names.Contains(token.ValueText)
                || token.LeadingTrivia.Any(nested => nested.IsKind(SyntaxKind.DisabledTextTrivia))
                || token.TrailingTrivia.Any(nested => nested.IsKind(SyntaxKind.DisabledTextTrivia)))) return false;
        }

        return true;
    }

    /// <summary>Checks the owning compilation for conflicting partial or inherited members.</summary>
    public static async Task<string?> SafeProjectDesignerPathAsync(
        Project project, string designerPath, string designerText, string settingsXml,
        CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings(settingsXml);
        var expectedPath = PathIdentity.Canonical(designerPath);
        var documents = project.Solution.Projects.SelectMany(candidate => candidate.Documents)
            .Where(document => document.FilePath is not null
            && string.Equals(PathIdentity.Canonical(document.FilePath), expectedPath, StringComparison.Ordinal)).ToArray();
        if (documents.Length != 1 || documents[0].Project.Id != project.Id) return null;

        var document = documents[0];
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(text.ToString(), designerText, StringComparison.Ordinal)) return null;

        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || model is null) return null;
        var blocks = root.DescendantNodes().OfType<ClassBlockSyntax>().Where(IsStandardClass).ToArray();
        if (blocks.Length != 1 || model.GetDeclaredSymbol(blocks[0].ClassStatement, cancellationToken) is not INamedTypeSymbol type
            || !HasTrustedSettingsBase(type) || !HasTrustedGeneratedMarker(type)) return null;
        if (settings.Values.Any(setting => setting.Default.Any(character => character is '\r' or '\n' or '\t'))
            && !HasTrustedVisualBasicConstants(model.Compilation)) return null;

        foreach (var property in blocks[0].Members.OfType<PropertyBlockSyntax>())
        {
            if (DefaultLiteral(property) is null) continue;
            if (model.GetDeclaredSymbol(property.PropertyStatement, cancellationToken) is not IPropertySymbol settingProperty
                || settingProperty.GetAttributes().Any(attribute => !IsTrustedAttribute(attribute))) return null;
        }

        foreach (var name in settings.Keys)
        {
            var accessorNames = new[] { "get_" + name, "set_" + name };
            foreach (var accessor in type.GetMembers().Where(member => accessorNames.Contains(member.Name, StringComparer.OrdinalIgnoreCase)))
            {
                if (accessor is not IMethodSymbol { AssociatedSymbol: IPropertySymbol property }
                    || !string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                    || property.DeclaringSyntaxReferences.Length != 1) return null;
                var declaration = property.DeclaringSyntaxReferences[0];
                if (declaration.SyntaxTree != root.SyntaxTree || !blocks[0].Span.Contains(declaration.Span)) return null;
            }
            foreach (var member in type.GetMembers().Where(member =>
                string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                if (member is not IPropertySymbol || member.DeclaringSyntaxReferences.Length != 1) return null;
                var declaration = member.DeclaringSyntaxReferences[0];
                if (declaration.SyntaxTree != root.SyntaxTree || !blocks[0].Span.Contains(declaration.Span)) return null;
            }

            for (var inherited = type.BaseType; inherited is not null; inherited = inherited.BaseType)
            {
                if (inherited.GetMembers().Any(member =>
                    string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)
                    || accessorNames.Contains(member.Name, StringComparer.OrdinalIgnoreCase))) return null;
            }
        }

        return document.FilePath;
    }

    /// <summary>Updates supported settings properties while preserving surrounding source text.</summary>
    public static string Update(string settingsXml, string designerText)
    {
        var settings = ReadSettings(settingsXml);
        return Update(settings, designerText);
    }

    internal static (IReadOnlyDictionary<string, Setting> Current, IReadOnlyDictionary<string, Setting> Previous, string UpdatedDesigner)
        ReadConfigurationModel(string settingsXml, string designerText)
    {
        var settings = ReadSettings(settingsXml);
        var updatedDesigner = Update(settings, designerText);
        var root = VisualBasicSyntaxTree.ParseText(designerText).GetRoot();
        var block = root.DescendantNodes().OfType<ClassBlockSyntax>().Single(IsStandardClass);
        var previous = new Dictionary<string, Setting>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in block.Members.OfType<PropertyBlockSyntax>())
        {
            var existing = ExistingSetting(property, DefaultLiteral(property));
            if (existing is not null) previous.Add(property.PropertyStatement.Identifier.ValueText, existing);
        }
        return (settings, previous, updatedDesigner);
    }

    private static string Update(Dictionary<string, Setting> settings, string designerText)
    {
        var root = VisualBasicSyntaxTree.ParseText(designerText).GetRoot();
        if (root.ContainsDiagnostics) throw Unsupported();

        var classes = root.DescendantNodes().OfType<ClassBlockSyntax>()
            .Where(IsStandardClass)
            .ToArray();
        if (classes.Length != 1) throw Unsupported();
        if (root.DescendantNodes().OfType<ClassBlockSyntax>().Count(block =>
            string.Equals(block.ClassStatement.Identifier.ValueText, "MySettings", StringComparison.OrdinalIgnoreCase)) != 1)
            throw Unsupported();
        var properties = classes[0].Members.OfType<PropertyBlockSyntax>().ToArray();
        var edits = new List<TextChange>();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verifiedProperties = new List<PropertyBlockSyntax>();
        foreach (var property in properties)
        {
            var name = property.PropertyStatement.Identifier.ValueText;
            var attributes = property.PropertyStatement.AttributeLists.SelectMany(list => list.Attributes)
                .Select(attribute => attribute.Name.ToString()).ToArray();
            var isSetting = attributes.Any(attribute => attribute.EndsWith("ScopedSettingAttribute", StringComparison.Ordinal)
                || attribute.EndsWith("DefaultSettingValueAttribute", StringComparison.Ordinal));
            if (!isSetting)
            {
                if (settings.ContainsKey(name)) throw Unsupported();
                continue;
            }

            if (IsInsideConditional(root, property.SpanStart)) throw Unsupported();
            var expression = DefaultLiteral(property);
            var existing = ExistingSetting(property, expression);
            if (expression is null || existing is null || !found.Add(name)
                || !IsStandardProperty(property, name, existing, existing.Default)) throw Unsupported();
            verifiedProperties.Add(property);

            if (!settings.TryGetValue(name, out var setting))
            {
                edits.Add(new TextChange(property.Span, ""));
                continue;
            }

            if (existing.Scope != setting.Scope || existing.TypeName != setting.TypeName) throw Unsupported();

            var replacement = DefaultExpression(setting.Default);
            if (!string.Equals(expression.ToString(), replacement, StringComparison.Ordinal))
                edits.Add(new TextChange(expression.Span, replacement));
        }

        if (HasUnverifiableConditionalMembers(root, settings.Keys, verifiedProperties)) throw Unsupported();
        var missing = settings.Where(pair => !found.Contains(pair.Key)).ToArray();
        if (missing.Length > 0)
        {
            // Insertion inside a conditional branch could make the property disappear in another build.
            if (IsInsideConditional(root, classes[0].EndClassStatement.SpanStart)) throw Unsupported();
            foreach (var pair in missing)
            {
                if (classes[0].Members.Any(member => member.DescendantTokens()
                    .Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                        && string.Equals(token.ValueText, pair.Key, StringComparison.OrdinalIgnoreCase)))) throw Unsupported();
            }

            var source = SourceText.From(designerText);
            var closingLine = source.Lines.GetLineFromPosition(classes[0].EndClassStatement.SpanStart);
            var closingIndent = source.ToString(TextSpan.FromBounds(closingLine.Start, classes[0].EndClassStatement.SpanStart));
            if (closingIndent.Any(character => character is not (' ' or '\t'))) throw Unsupported();
            var indentation = closingIndent + "    ";
            var newline = designerText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var additions = string.Join(newline + newline, missing.Select(pair =>
                CreateProperty(pair.Key, pair.Value, indentation, newline))) + newline;
            edits.Add(new TextChange(new TextSpan(closingLine.Start, 0), additions));
        }

        var updated = SourceText.From(designerText).WithChanges(edits).ToString();
        if (VisualBasicSyntaxTree.ParseText(updated).GetRoot().ContainsDiagnostics) throw Unsupported();
        return updated;
    }

    private static bool HasUnverifiableConditionalMembers(SyntaxNode root, IEnumerable<string> settingNames,
        IReadOnlyList<PropertyBlockSyntax> verifiedProperties)
    {
        var names = settingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in settingNames)
        {
            names.Add("get_" + name);
            names.Add("set_" + name);
        }
        var triviaItems = root.DescendantTrivia(descendIntoTrivia: true).ToArray();
        var hasConditional = triviaItems.Any(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)
            || trivia.GetStructure()?.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElseIfDirectiveTrivia
                or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia);
        if (hasConditional && root.DescendantTokens(descendIntoTrivia: true).Any(token =>
            token.IsKind(SyntaxKind.IdentifierToken) && names.Contains(token.ValueText)
            && !verifiedProperties.Any(property => property.Span.Contains(token.Span)))) return true;

        foreach (var trivia in triviaItems)
        {
            if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia)) continue;

            // Disabled regions can contain a member that only collides in another build configuration.
            var source = "Class __BasaltSettingsProbe\n" + trivia.ToString() + "\nEnd Class";
            var inactiveRoot = VisualBasicSyntaxTree.ParseText(source).GetRoot();
            if (inactiveRoot.ContainsDiagnostics || inactiveRoot.DescendantNodes().OfType<PropertyStatementSyntax>().Any()
                || inactiveRoot.DescendantTokens().Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                    && names.Contains(token.ValueText))) return true;
        }

        return false;
    }

    private static Setting? ExistingSetting(PropertyBlockSyntax property, ExpressionSyntax? expression)
    {
        if (expression is null || !TryReadDefault(expression, out var defaultValue)
            || property.PropertyStatement.AsClause is not SimpleAsClauseSyntax clause) return null;
        var typeName = clause.Type.ToString();
        if (!ScalarTypes.Any(scalar => scalar.VisualBasicName == typeName)) return null;
        var attributes = property.PropertyStatement.AttributeLists.SelectMany(list => list.Attributes)
            .Select(attribute => attribute.Name.ToString()).ToArray();
        var user = attributes.Contains("Global.System.Configuration.UserScopedSettingAttribute");
        var application = attributes.Contains("Global.System.Configuration.ApplicationScopedSettingAttribute");
        if (user == application) return null;
        return new Setting(user ? "User" : "Application", typeName, defaultValue);
    }

    private static bool IsInsideConditional(SyntaxNode root, int position)
    {
        var depth = 0;
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true).Where(trivia => trivia.SpanStart < position))
        {
            if (!trivia.IsDirective) continue;
            var kind = trivia.GetStructure()?.Kind().ToString();
            if (kind == "IfDirectiveTrivia") depth++;
            if (kind == "EndIfDirectiveTrivia") depth--;
            if (depth < 0) return true;
        }

        return depth != 0;
    }

    private static string CreateProperty(string name, Setting setting, string indentation, string newline)
    {
        var identifier = EscapedIdentifier(name) ?? throw Unsupported();
        var quotedName = SyntaxFactory.Literal(name).ToString();
        var quotedDefault = DefaultExpression(setting.Default);
        var readOnly = setting.Scope == "Application" ? "ReadOnly " : "";
        var lines = new List<string>
        {
            $"<Global.System.Configuration.{setting.Scope}ScopedSettingAttribute(), _",
            " Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _",
            $" Global.System.Configuration.DefaultSettingValueAttribute({quotedDefault})> _",
            $"Public {readOnly}Property {identifier}() As {setting.TypeName}",
            "    Get",
            $"        Return CType(Me({quotedName}), {setting.TypeName})",
            "    End Get"
        };
        if (setting.Scope == "User")
        {
            lines.Add($"    Set(ByVal value As {setting.TypeName})");
            lines.Add($"        Me({quotedName}) = value");
            lines.Add("    End Set");
        }

        lines.Add("End Property");
        return string.Join(newline, lines.Select(line => indentation + line));
    }

    private static string? EscapedIdentifier(string name)
    {
        var token = SyntaxFactory.ParseToken($"[{name}]");
        return token.IsKind(SyntaxKind.IdentifierToken) && !token.ContainsDiagnostics
            && token.ValueText == name && token.ToFullString() == $"[{name}]"
            ? token.ToString()
            : null;
    }

    private static Dictionary<string, Setting> ReadSettings(string xml)
    {
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var root = document.Root;
        if (root?.Name != XName.Get("SettingsFile", "uri:settings")) throw Unsupported();
        if ((string?)root.Attribute("CurrentProfile") != "(Default)"
            || (string?)root.Attribute("GeneratedClassNamespace") is not (null or "My")
            || (string?)root.Attribute("GeneratedClassName") is not (null or "MySettings")
            || root.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration
                && attribute.Name.LocalName is not ("CurrentProfile" or "GeneratedClassNamespace" or "GeneratedClassName"))
            || root.Elements().Any(element => element.Name != root.Name.Namespace + "Profiles"
                && element.Name != root.Name.Namespace + "Settings")) throw Unsupported();
        var profiles = root.Elements(root.Name.Namespace + "Profiles").ToArray();
        if (profiles.Length > 1 || profiles.Any(profile => profile.HasElements)) throw Unsupported();
        var container = root.Element(root.Name.Namespace + "Settings");
        if (container is null || container.HasAttributes
            || root.Elements(root.Name.Namespace + "Settings").Skip(1).Any()) throw Unsupported();

        var settings = new Dictionary<string, Setting>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in container.Elements())
        {
            if (element.Name != root.Name.Namespace + "Setting") throw Unsupported();
            var name = (string?)element.Attribute("Name");
            var type = (string?)element.Attribute("Type");
            var scope = (string?)element.Attribute("Scope");
            var serialization = (string?)element.Attribute("SerializeAs");
            var values = element.Elements().ToArray();
            var typeName = ScalarTypes.FirstOrDefault(scalar => scalar.SystemName == type)?.VisualBasicName;
            if (string.IsNullOrEmpty(name) || EscapedIdentifier(name) is null
                || typeName is null || scope is not ("User" or "Application")
                || serialization is not (null or "String")
                || element.Attributes().Any(attribute => attribute.Name.LocalName is not ("Name" or "Type" or "Scope" or "SerializeAs"))
                || values.Length != 1 || values[0].Name != root.Name.Namespace + "Value"
                || (string?)values[0].Attribute("Profile") != "(Default)"
                || values[0].Attributes().Any(attribute => attribute.Name.LocalName != "Profile")
                || values[0].HasElements || values[0].Value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
                || !ValidDefault(typeName, values[0].Value)
                || !settings.TryAdd(name, new Setting(scope, typeName, values[0].Value)))
                throw Unsupported();
        }

        return settings;
    }

    private sealed record ScalarType(string SystemName, string VisualBasicName, Type RuntimeType);

    private static readonly ScalarType[] ScalarTypes =
    [
        new("System.String", "String", typeof(string)),
        new("System.Boolean", "Boolean", typeof(bool)),
        new("System.SByte", "SByte", typeof(sbyte)),
        new("System.Byte", "Byte", typeof(byte)),
        new("System.Int16", "Short", typeof(short)),
        new("System.UInt16", "UShort", typeof(ushort)),
        new("System.Int32", "Integer", typeof(int)),
        new("System.UInt32", "UInteger", typeof(uint)),
        new("System.Int64", "Long", typeof(long)),
        new("System.UInt64", "ULong", typeof(ulong)),
        new("System.Single", "Single", typeof(float)),
        new("System.Double", "Double", typeof(double)),
        new("System.Decimal", "Decimal", typeof(decimal)),
        new("System.Char", "Char", typeof(char)),
        new("System.DateTime", "Date", typeof(DateTime)),
        new("System.TimeSpan", "Global.System.TimeSpan", typeof(TimeSpan))
    ];

    private static bool ValidDefault(string typeName, string value)
    {
        if (typeName == "String") return true;
        if (typeName == "Boolean") return bool.TryParse(value, out _);
        if (typeName == "Integer") return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

        var scalar = ScalarTypes.FirstOrDefault(candidate => candidate.VisualBasicName == typeName);
        if (scalar is null) return false;
        try
        {
            // Settings providers interpret string defaults with invariant type conversion.
            var converted = TypeDescriptor.GetConverter(scalar.RuntimeType).ConvertFromInvariantString(value);
            if (converted is float single && !float.IsFinite(single)) return false;
            if (converted is double number && !double.IsFinite(number)) return false;
            return converted is not null && converted.GetType() == scalar.RuntimeType;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool IsStandardClass(ClassBlockSyntax block)
    {
        if (!string.Equals(block.ClassStatement.Identifier.ValueText, "MySettings", StringComparison.OrdinalIgnoreCase)
            || block.Parent is not NamespaceBlockSyntax namespaceBlock
            || namespaceBlock.Parent is not CompilationUnitSyntax
            || !string.Equals(namespaceBlock.NamespaceStatement.Name.ToString(), "My", StringComparison.OrdinalIgnoreCase))
            return false;

        var marker = block.ClassStatement.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => attribute.Name.ToString() == "Global.System.CodeDom.Compiler.GeneratedCodeAttribute"
                && attribute.ArgumentList?.Arguments.FirstOrDefault() is SimpleArgumentSyntax argument
                && argument.Expression is LiteralExpressionSyntax literal
                && literal.Token.ValueText == "Microsoft.VisualStudio.Editors.SettingsDesigner.SettingsSingleFileGenerator");
        return marker && block.Inherits.SelectMany(statement => statement.Types)
            .Any(type => type.ToString() == "Global.System.Configuration.ApplicationSettingsBase");
    }

    private static string DefaultExpression(string value)
    {
        var parts = new List<string>();
        var segment = new System.Text.StringBuilder();
        foreach (var character in value)
        {
            if (character is not ('\r' or '\n' or '\t'))
            {
                segment.Append(character);
                continue;
            }
            if (segment.Length > 0)
            {
                parts.Add(SyntaxFactory.Literal(segment.ToString()).ToString());
                segment.Clear();
            }
            var constant = character switch { '\r' => "vbCr", '\n' => "vbLf", _ => "vbTab" };
            parts.Add("Global.Microsoft.VisualBasic.Constants." + constant);
        }
        if (segment.Length > 0 || parts.Count == 0)
            parts.Add(SyntaxFactory.Literal(segment.ToString()).ToString());
        var source = string.Join(" & ", parts);
        if (SyntaxFactory.ParseExpression(source).ContainsDiagnostics) throw Unsupported();
        return source;
    }

    private static bool TryReadDefault(ExpressionSyntax expression, out string value)
    {
        if (expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = literal.Token.ValueText;
            return true;
        }
        if (expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.ConcatenateExpression)
            && TryReadDefault(binary.Left, out var left) && TryReadDefault(binary.Right, out var right))
        {
            value = left + right;
            return true;
        }
        value = expression.ToString() switch
        {
            "Global.Microsoft.VisualBasic.Constants.vbCr" => "\r",
            "Global.Microsoft.VisualBasic.Constants.vbLf" => "\n",
            "Global.Microsoft.VisualBasic.Constants.vbTab" => "\t",
            _ => ""
        };
        return value.Length != 0;
    }

    private static ExpressionSyntax? DefaultLiteral(PropertyBlockSyntax property)
    {
        var attributes = property.PropertyStatement.AttributeLists.SelectMany(list => list.Attributes)
            .Where(attribute => attribute.Name.ToString() == "Global.System.Configuration.DefaultSettingValueAttribute")
            .ToArray();
        return attributes.Length == 1 && attributes[0].ArgumentList?.Arguments.SingleOrDefault() is SimpleArgumentSyntax argument
            ? argument.Expression
            : null;
    }

    private static bool IsStandardProperty(PropertyBlockSyntax property, string name, Setting setting, string originalDefault)
    {
        if (property.GetLeadingTrivia().Any(IsComment) || property.GetTrailingTrivia().Any(IsComment)) return false;
        if (property.DescendantTrivia(descendIntoTrivia: true).Any(trivia =>
            property.Span.Contains(trivia.Span)
            && (trivia.IsDirective || IsComment(trivia)))) return false;

        var quotedName = SyntaxFactory.Literal(name).ToString();
        var quotedDefault = DefaultExpression(originalDefault);
        var setter = setting.Scope == "User" ? $"Set\nMe({quotedName}) = value\nEnd Set" : "";
        var readOnly = setting.Scope == "Application" ? "ReadOnly " : "";
        var identifier = property.PropertyStatement.Identifier.Text;
        var source = $"""
            Class C
            <Global.System.Configuration.{setting.Scope}ScopedSettingAttribute(), _
             Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
             Global.System.Configuration.DefaultSettingValueAttribute({quotedDefault})> _
            Public {readOnly}Property {identifier}() As {setting.TypeName}
                Get
                    Return CType(Me({quotedName}), {setting.TypeName})
                End Get
                {setter}
            End Property
            End Class
            """;
        var expected = VisualBasicSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<PropertyBlockSyntax>().SingleOrDefault();
        if (expected is not null && string.Equals(
            property.WithoutLeadingTrivia().WithoutTrailingTrivia().NormalizeWhitespace().ToFullString(),
            expected.WithoutLeadingTrivia().WithoutTrailingTrivia().NormalizeWhitespace().ToFullString(),
            StringComparison.Ordinal)) return true;

        if (setting.Scope != "User") return false;
        var explicitSetterBody = $"Set(ByVal value As {setting.TypeName})\nMe({quotedName}) = value\nEnd Set";
        var explicitSetter = source.Replace(setter, explicitSetterBody, StringComparison.Ordinal);
        expected = VisualBasicSyntaxTree.ParseText(explicitSetter).GetRoot()
            .DescendantNodes().OfType<PropertyBlockSyntax>().SingleOrDefault();
        return expected is not null && string.Equals(
            property.WithoutLeadingTrivia().WithoutTrailingTrivia().NormalizeWhitespace().ToFullString(),
            expected.WithoutLeadingTrivia().WithoutTrailingTrivia().NormalizeWhitespace().ToFullString(),
            StringComparison.Ordinal);
    }

    private static bool IsComment(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.CommentTrivia) || trivia.GetStructure() is DocumentationCommentTriviaSyntax;

    private static InvalidDataException Unsupported() => new("The settings or generated designer are not supported.");

    internal sealed record Setting(string Scope, string TypeName, string Default);
}
