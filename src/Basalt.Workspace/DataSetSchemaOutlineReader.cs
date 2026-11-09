using System.Collections.Immutable;
using System.Xml;
using System.Xml.Schema;

namespace Basalt.Workspace;

/// <summary>Why a schema outline could not be produced.</summary>
public enum DataSetSchemaOutlineUnavailableReason
{
    None,
    NotDataSet,
    Invalid,
    Unsupported,
    TooLarge
}
/// <summary>How a DataSet column is represented in XML.</summary>
public enum DataSetSchemaColumnMapping
{
    Element,
    Attribute,
    Hidden
}
/// <summary>A column's schema declaration, without a CLR type interpretation.</summary>
public sealed record DataSetSchemaColumn(
    string Name,
    string? XmlTypeName,
    bool? AllowsNull,
    DataSetSchemaColumnMapping Mapping);
/// <summary>A table and its inline column declarations.</summary>
public sealed record DataSetSchemaTable(string Name, ImmutableArray<DataSetSchemaColumn> Columns);
/// <summary>A read-only outline of a DataSet schema.</summary>
public sealed record DataSetSchemaOutline(string Name, ImmutableArray<DataSetSchemaTable> Tables);
/// <summary>An outline or a reason it cannot be safely shown.</summary>
public sealed record DataSetSchemaOutlineResult(DataSetSchemaOutline? Outline, DataSetSchemaOutlineUnavailableReason UnavailableReason);

/// <summary>Reads a limited inline DataSet schema without compiling or resolving it.</summary>
public static class DataSetSchemaOutlineReader
{
    private const int MaximumCharacters = 4 * 1024 * 1024;
    private const int MaximumNodes = 50_000;
    private const int MaximumDepth = 128;
    private const int MaximumTables = 256;
    private const int MaximumColumns = 4096;
    private const string DataSetMetadataNamespace = "urn:schemas-microsoft-com:xml-msdata";

    /// <summary>The largest schema text accepted by this bounded reader.</summary>
    public static int MaximumInputCharacters => MaximumCharacters;

    /// <summary>Parses captured editor text on a worker thread.</summary>
    public static Task<DataSetSchemaOutlineResult> ReadAsync(string schemaText, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(schemaText, cancellationToken), cancellationToken);

    private static DataSetSchemaOutlineResult Read(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Length > MaximumCharacters) return Unavailable(DataSetSchemaOutlineUnavailableReason.TooLarge);
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            var hasConstraints = false;
            using (var scan = XmlReader.Create(new StringReader(text), settings))
            {
                var nodeCount = 0;
                while (scan.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (scan.NodeType == XmlNodeType.Element && scan.NamespaceURI == XmlSchema.Namespace
                        && scan.LocalName is "key" or "keyref" or "unique") hasConstraints = true;
                    nodeCount += 1 + scan.AttributeCount;
                    if (nodeCount > MaximumNodes || scan.Depth > MaximumDepth)
                        return Unavailable(DataSetSchemaOutlineUnavailableReason.TooLarge);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = XmlReader.Create(new StringReader(text), settings);
            var invalid = false;
            var schema = XmlSchema.Read(reader, (_, _) => invalid = true);
            cancellationToken.ThrowIfCancellationRequested();
            if (invalid || schema is null) return Unavailable(DataSetSchemaOutlineUnavailableReason.Invalid);
            if (schema.Includes.Count != 0) return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
            return Outline(schema, hasConstraints, cancellationToken);
        }
        catch (XmlException) { return Unavailable(DataSetSchemaOutlineUnavailableReason.Invalid); }
        catch (XmlSchemaException) { return Unavailable(DataSetSchemaOutlineUnavailableReason.Invalid); }
    }

    private static DataSetSchemaOutlineResult Outline(XmlSchema schema, bool hasConstraints, CancellationToken cancellationToken)
    {
        var candidates = schema.Items.OfType<XmlSchemaElement>()
            .Where(element => Attribute(element, "IsDataSet") is "true" or "1")
            .Take(2).ToArray();
        if (candidates.Length == 0) return Unavailable(DataSetSchemaOutlineUnavailableReason.NotDataSet);
        if (candidates.Length != 1 || schema.Items.OfType<XmlSchemaElement>().Skip(1).Any())
            return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
        var root = candidates[0];
        if (!Named(root.Name, root.RefName) || Attribute(root, "DataSetName") is not null
            || root.SchemaType is not XmlSchemaComplexType complex
            || !root.SchemaTypeName.IsEmpty || complex.IsMixed || complex.AnyAttribute is not null
            || complex.ContentModel is not null || complex.Attributes.Count != 0
            || complex.Particle is not XmlSchemaChoice choice)
            return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
        if (schema.Items.OfType<XmlSchemaComplexType>().Any())
            return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
        var simpleTypes = new Dictionary<XmlQualifiedName, XmlSchemaSimpleType>();
        foreach (var simpleType in schema.Items.OfType<XmlSchemaSimpleType>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(simpleType.Name)
                || !simpleTypes.TryAdd(new XmlQualifiedName(simpleType.Name, schema.TargetNamespace ?? ""), simpleType))
                return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
        }
        var tables = ImmutableArray.CreateBuilder<DataSetSchemaTable>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var columnCount = 0;
        foreach (var item in choice.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tables.Count >= MaximumTables || item is not XmlSchemaElement table
                || !TryTable(table, simpleTypes, ref columnCount, cancellationToken, out var parsed)
                || !names.Add(parsed.Name)) return Unavailable(DataSetSchemaOutlineUnavailableReason.Unsupported);
            if (hasConstraints)
            {
                parsed = parsed with { Columns = parsed.Columns.Select(column => column with { AllowsNull = null }).ToImmutableArray() };
            }
            tables.Add(parsed);
        }
        return new DataSetSchemaOutlineResult(
            new DataSetSchemaOutline(XmlConvert.DecodeName(root.Name!), tables.ToImmutable()),
            DataSetSchemaOutlineUnavailableReason.None);
    }

    private static bool TryTable(XmlSchemaElement table, Dictionary<XmlQualifiedName, XmlSchemaSimpleType> simpleTypes,
        ref int totalColumns, CancellationToken cancellationToken, out DataSetSchemaTable result)
    {
        result = null!;
        if (!Named(table.Name, table.RefName) || Attribute(table, "TableName") is not null
            || table.SchemaType is not XmlSchemaComplexType type
            || !table.SchemaTypeName.IsEmpty || type.IsMixed || type.ContentModel is not null || type.AnyAttribute is not null
            || (type.Particle is not null && type.Particle is not XmlSchemaSequence)) return false;
        var columns = ImmutableArray.CreateBuilder<DataSetSchemaColumn>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (type.Particle is XmlSchemaSequence sequence)
        {
            foreach (var item in sequence.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item is not XmlSchemaElement column || !TryElement(column, simpleTypes, cancellationToken, out var parsed)
                    || !AddColumn(parsed, columns, names, ref totalColumns)) return false;
            }
        }
        foreach (var item in type.Attributes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not XmlSchemaAttribute attribute || !TryAttribute(attribute, simpleTypes, cancellationToken, out var parsed)
                || !AddColumn(parsed, columns, names, ref totalColumns)) return false;
        }
        result = new DataSetSchemaTable(XmlConvert.DecodeName(table.Name!), columns.ToImmutable());
        return true;
    }

    private static bool AddColumn(DataSetSchemaColumn column, ImmutableArray<DataSetSchemaColumn>.Builder columns,
        HashSet<string> names, ref int totalColumns)
    {
        if (++totalColumns > MaximumColumns || !names.Add(column.Name)) return false;
        columns.Add(column);
        return true;
    }

    private static bool TryElement(XmlSchemaElement element, Dictionary<XmlQualifiedName, XmlSchemaSimpleType> simpleTypes,
        CancellationToken cancellationToken, out DataSetSchemaColumn result)
    {
        result = null!;
        if (!Named(element.Name, element.RefName) || Attribute(element, "ColumnName") is not null
            || Attribute(element, "ColumnMapping") is not null
            || element.MaxOccurs > 1
            || !TryType(element.SchemaTypeName, element.SchemaType, simpleTypes, cancellationToken, out var name)) return false;
        result = new DataSetSchemaColumn(XmlConvert.DecodeName(element.Name!), name,
            Attribute(element, "AllowDBNull") is null ? element.MinOccurs == 0 || element.IsNillable : null,
            DataSetSchemaColumnMapping.Element);
        return true;
    }

    private static bool TryAttribute(XmlSchemaAttribute attribute, Dictionary<XmlQualifiedName, XmlSchemaSimpleType> simpleTypes,
        CancellationToken cancellationToken, out DataSetSchemaColumn result)
    {
        result = null!;
        if (!Named(attribute.Name, attribute.RefName) || Attribute(attribute, "ColumnName") is not null
            || Attribute(attribute, "ColumnMapping") is not null
            || !TryType(attribute.SchemaTypeName, attribute.SchemaType, simpleTypes, cancellationToken, out var name)) return false;
        var hidden = attribute.Use == XmlSchemaUse.Prohibited;
        var allowNull = Attribute(attribute, "AllowDBNull");
        bool? nullable = null;
        if (hidden) nullable = ParseBoolean(allowNull);
        else if (allowNull is null) nullable = attribute.Use != XmlSchemaUse.Required;
        result = new DataSetSchemaColumn(XmlConvert.DecodeName(attribute.Name!), name, nullable,
            hidden ? DataSetSchemaColumnMapping.Hidden : DataSetSchemaColumnMapping.Attribute);
        return true;
    }

    private static bool TryType(XmlQualifiedName declared, XmlSchemaType? schemaType,
        Dictionary<XmlQualifiedName, XmlSchemaSimpleType> simpleTypes, CancellationToken cancellationToken, out string? name)
    {
        name = declared.IsEmpty ? null : declared.Name;
        if (schemaType is not null && !declared.IsEmpty) return false;
        if (schemaType is null && declared.IsEmpty) return true;
        var seen = new HashSet<XmlQualifiedName>();
        var currentName = declared;
        var currentType = schemaType;
        for (var depth = 0; depth < MaximumDepth; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentType is null)
            {
                if (currentName.IsEmpty || !seen.Add(currentName)) return false;
                if (currentName.Namespace == XmlSchema.Namespace)
                    return XmlSchemaType.GetBuiltInSimpleType(currentName) is not null;
                if (!simpleTypes.TryGetValue(currentName, out var simpleType)) return false;
                currentType = simpleType;
            }
            if (currentType is not XmlSchemaSimpleType simple
                || simple.Content is not XmlSchemaSimpleTypeRestriction restriction) return false;
            if (!restriction.BaseTypeName.IsEmpty && restriction.BaseType is not null) return false;
            currentName = restriction.BaseTypeName;
            currentType = restriction.BaseType;
            if (name is null && !currentName.IsEmpty) name = currentName.Name;
        }
        return false;
    }

    private static bool Named(string? name, XmlQualifiedName reference) => !string.IsNullOrEmpty(name) && reference.IsEmpty;
    private static string? Attribute(XmlSchemaAnnotated item, string localName) => item.UnhandledAttributes?
        .FirstOrDefault(attribute => attribute.NamespaceURI == DataSetMetadataNamespace && attribute.LocalName == localName)?.Value;
    private static bool? ParseBoolean(string? value) => value switch { "true" or "1" => true, "false" or "0" => false, _ => null };
    private static DataSetSchemaOutlineResult Unavailable(DataSetSchemaOutlineUnavailableReason reason) => new(null, reason);
}
