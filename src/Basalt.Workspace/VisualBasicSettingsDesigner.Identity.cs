using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace;

public static partial class VisualBasicSettingsDesigner
{
    /// <summary>Returns the default CLR settings group when the class uses a known initialization shape.</summary>
    public static async Task<string?> VerifiedGroupNameAsync(
        Project project, string designerPath, CancellationToken cancellationToken = default)
    {
        var expectedPath = PathIdentity.Canonical(designerPath);
        var documents = project.Solution.Projects.SelectMany(candidate => candidate.Documents)
            .Where(document => document.FilePath is not null
                && string.Equals(PathIdentity.Canonical(document.FilePath), expectedPath, StringComparison.Ordinal))
            .ToArray();
        if (documents.Length != 1 || documents[0].Project.Id != project.Id) return null;
        var root = await documents[0].GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var semantic = await documents[0].GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semantic is null) return null;
        var blocks = root.DescendantNodes().OfType<ClassBlockSyntax>().Where(IsStandardClass).ToArray();
        if (blocks.Length != 1 || semantic.GetDeclaredSymbol(blocks[0].ClassStatement, cancellationToken) is not INamedTypeSymbol type)
            return null;
        if (!type.IsSealed || !HasTrustedSettingsBase(type)
            || type.DeclaringSyntaxReferences.Length != 1 || type.InstanceConstructors.Any(constructor => !constructor.IsImplicitlyDeclared)
            || type.StaticConstructors.Any(constructor => !constructor.IsImplicitlyDeclared)
            || type.GetMembers().OfType<IMethodSymbol>().Any(method => method.IsOverride)) return null;
        var permittedAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.CodeDom.Compiler.GeneratedCodeAttribute",
            "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
            "System.ComponentModel.EditorBrowsableAttribute",
            "System.Diagnostics.DebuggerNonUserCodeAttribute"
        };
        if (type.GetAttributes().Any(attribute => attribute.AttributeClass is null
            || !permittedAttributes.Contains(attribute.AttributeClass.ToDisplayString())
            || !IsTrustedAttribute(attribute))) return null;
        if (!HasTrustedGeneratedMarker(type)) return null;
        if (!HasKnownInitialization(blocks[0], semantic, type, cancellationToken)) return null;
        if (!await HasKnownSettingsModuleAsync(project, type, cancellationToken).ConfigureAwait(false)) return null;

        var names = new Stack<string>();
        for (var current = type.ContainingNamespace; !current.IsGlobalNamespace; current = current.ContainingNamespace)
            names.Push(current.MetadataName);
        return string.Join(".", names.Append(type.MetadataName));
    }

    private static bool HasTrustedSettingsBase(INamedTypeSymbol type)
    {
        var baseType = type.BaseType;
        if (baseType?.ToDisplayString() != "System.Configuration.ApplicationSettingsBase") return false;
        var identity = baseType.ContainingAssembly.Identity;
        var token = Convert.ToHexStringLower(identity.PublicKeyToken.AsSpan());
        return (identity.Name == "System.Configuration.ConfigurationManager" && token == "cc7b13ffcd2ddd51")
            || (identity.Name == "System" && token == "b77a5c561934e089");
    }

    private static async Task<bool> HasKnownSettingsModuleAsync(Project project, INamedTypeSymbol type,
        CancellationToken cancellationToken)
    {
        var matchingModules = 0;
        foreach (var document in project.Documents)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root is null) return false;
            foreach (var block in root.DescendantNodes().OfType<ModuleBlockSyntax>().Where(module =>
                string.Equals(module.ModuleStatement.Identifier.ValueText, "MySettingsProperty", StringComparison.OrdinalIgnoreCase)))
            {
                var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (model?.GetDeclaredSymbol(block.ModuleStatement, cancellationToken) is not INamedTypeSymbol module) return false;
                if (!SymbolEqualityComparer.Default.Equals(module.ContainingNamespace, type.ContainingNamespace)) continue;
                if (++matchingModules != 1 || block.Members.Count != 1
                    || block.Members[0] is not PropertyBlockSyntax property
                    || !string.Equals(property.PropertyStatement.Identifier.ValueText, "Settings", StringComparison.OrdinalIgnoreCase)
                    || !property.PropertyStatement.Modifiers.Any(SyntaxKind.ReadOnlyKeyword)
                    || property.Accessors.Count != 1) return false;
                if (model.GetDeclaredSymbol(property.PropertyStatement, cancellationToken) is not IPropertySymbol settings
                    || !settings.IsStatic || settings.Parameters.Length != 0
                    || !SymbolEqualityComparer.Default.Equals(settings.Type, type)) return false;
                var accessor = property.Accessors[0];
                if (!accessor.IsKind(SyntaxKind.GetAccessorBlock) || accessor.Statements.Count != 1
                    || accessor.Statements[0] is not ReturnStatementSyntax { Expression: MemberAccessExpressionSyntax access }
                    || access.Expression is not IdentifierNameSyntax
                    || model.GetSymbolInfo(access, cancellationToken).Symbol is not IPropertySymbol target
                    || !string.Equals(target.Name, "Default", StringComparison.OrdinalIgnoreCase)
                    || !SymbolEqualityComparer.Default.Equals(target.ContainingType, type)) return false;
            }
        }
        return true;
    }

    private static bool HasTrustedGeneratedMarker(INamedTypeSymbol type) => type.GetAttributes().Any(attribute =>
        attribute.AttributeClass?.ToDisplayString() == "System.CodeDom.Compiler.GeneratedCodeAttribute"
        && IsTrustedAttribute(attribute)
        && attribute.ConstructorArguments.Length > 0
        && attribute.ConstructorArguments[0].Value is string tool
        && tool == "Microsoft.VisualStudio.Editors.SettingsDesigner.SettingsSingleFileGenerator");

    private static bool HasTrustedVisualBasicConstants(Compilation compilation)
    {
        var constants = compilation.GetTypeByMetadataName("Microsoft.VisualBasic.Constants");
        if (constants is null || constants.Locations.Any(location => location.IsInSource)) return false;
        var identity = constants.ContainingAssembly.Identity;
        if (identity.Name is not ("Microsoft.VisualBasic.Core" or "Microsoft.VisualBasic")
            || Convert.ToHexStringLower(identity.PublicKeyToken.AsSpan()) != "b03f5f7f11d50a3a") return false;
        foreach (var (name, expected) in new[] { ("vbCr", "\r"), ("vbLf", "\n"), ("vbTab", "\t") })
        {
            var members = constants.GetMembers(name).OfType<IFieldSymbol>().ToArray();
            if (members.Length != 1 || !members[0].HasConstantValue || !Equals(members[0].ConstantValue, expected)) return false;
        }
        return true;
    }

    private static bool IsTrustedAttribute(AttributeData attribute)
    {
        var attributeType = attribute.AttributeClass;
        if (attributeType is null || attributeType.Locations.Any(location => location.IsInSource)) return false;
        var identity = attributeType.ContainingAssembly.Identity;
        var token = Convert.ToHexStringLower(identity.PublicKeyToken.AsSpan());
        return identity.Name switch
        {
            "System" or "mscorlib" => token == "b77a5c561934e089",
            "System.Runtime" or "System.ComponentModel.Primitives" or "System.Diagnostics.Tools" => token == "b03f5f7f11d50a3a",
            "System.Private.CoreLib" => token == "7cec85d7bea7798e",
            "System.Configuration.ConfigurationManager" => token == "cc7b13ffcd2ddd51",
            _ => false
        };
    }

    private static bool HasKnownInitialization(ClassBlockSyntax block, SemanticModel semantic,
        INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        // Auto-properties and events can hide compiler-generated fields and initializer code.
        if (block.Members.Any(member => member is PropertyStatementSyntax or EventStatementSyntax or EventBlockSyntax))
            return false;
        if (block.DescendantNodes().OfType<MethodStatementSyntax>().Any(method => method.HandlesClause is not null))
            return false;
        var fields = block.Members.OfType<FieldDeclarationSyntax>().ToArray();
        if (fields.Length > 1) return false;
        IFieldSymbol? singleton = null;
        if (fields.Length == 1)
        {
            var field = fields[0];
            if (!field.Modifiers.Any(SyntaxKind.PrivateKeyword) || !field.Modifiers.Any(SyntaxKind.SharedKeyword)
                || field.Declarators.Count != 1) return false;
            var declarator = field.Declarators[0];
            if (declarator.Names.Count != 1 || !string.Equals(declarator.Names[0].Identifier.ValueText,
                "defaultInstance", StringComparison.OrdinalIgnoreCase)) return false;
            singleton = semantic.GetDeclaredSymbol(declarator.Names[0], cancellationToken) as IFieldSymbol;
            if (singleton is null || !singleton.IsStatic || singleton.DeclaredAccessibility != Accessibility.Private
                || !SymbolEqualityComparer.Default.Equals(singleton.Type, type)) return false;
            var initializer = declarator.AsClause is AsNewClauseSyntax asNew
                ? asNew.NewExpression
                : declarator.Initializer?.Value;
            if (initializer is null) return false;
            var compact = string.Concat(initializer.DescendantTokens().Select(token => token.Text));
            var simple = "NewMySettings()";
            var synchronized = "CType(Global.System.Configuration.ApplicationSettingsBase.Synchronized(NewMySettings()),MySettings)";
            if (compact != simple && compact != synchronized) return false;
            var creation = initializer.DescendantNodesAndSelf().OfType<ObjectCreationExpressionSyntax>().SingleOrDefault();
            if (creation is null || !SymbolEqualityComparer.Default.Equals(semantic.GetTypeInfo(creation, cancellationToken).Type, type))
                return false;
        }

        var defaults = block.Members.OfType<PropertyBlockSyntax>().Where(property =>
            string.Equals(property.PropertyStatement.Identifier.ValueText, "Default", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (defaults.Length == 0) return fields.Length == 0;
        if (defaults.Length != 1 || fields.Length != 1) return false;
        var property = defaults[0];
        if (!property.PropertyStatement.Modifiers.Any(SyntaxKind.SharedKeyword)
            || !property.PropertyStatement.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) || property.Accessors.Count != 1) return false;
        if (semantic.GetDeclaredSymbol(property.PropertyStatement, cancellationToken) is not IPropertySymbol defaultProperty
            || !defaultProperty.IsStatic || defaultProperty.Parameters.Length != 0
            || !SymbolEqualityComparer.Default.Equals(defaultProperty.Type, type)) return false;
        var accessor = property.Accessors[0];
        return accessor.IsKind(SyntaxKind.GetAccessorBlock) && accessor.Statements.Count == 1
            && accessor.Statements[0] is ReturnStatementSyntax { Expression: IdentifierNameSyntax identifier }
            && SymbolEqualityComparer.Default.Equals(semantic.GetSymbolInfo(identifier, cancellationToken).Symbol, singleton);
    }
}
