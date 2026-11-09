using System.Data;
using System.Globalization;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class DataSetSchemaOutlineReaderTests
{
    [Fact]
    public async Task ReadsTablesAndColumnsFromDataSetWrittenSchema()
    {
        using var dataSet = new DataSet("Shop");
        var customers = dataSet.Tables.Add("Customers");
        customers.Columns.Add("Id", typeof(int)).AllowDBNull = false;
        customers.Columns.Add("Display Name", typeof(string));
        customers.Columns.Add("Code", typeof(string)).ColumnMapping = MappingType.Attribute;
        customers.Columns.Add("Internal", typeof(string)).ColumnMapping = MappingType.Hidden;
        customers.Columns.Add("literal_x0020_", typeof(string));
        var orders = dataSet.Tables.Add("Orders");
        orders.Columns.Add("Amount", typeof(decimal));
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        dataSet.WriteXmlSchema(writer);

        var result = await DataSetSchemaOutlineReader.ReadAsync(writer.ToString());
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.None, result.UnavailableReason);
        var outline = Assert.IsType<DataSetSchemaOutline>(result.Outline);
        Assert.Equal("Shop", outline.Name);
        var customer = Assert.Single(outline.Tables, table => table.Name == "Customers");
        Assert.Contains(outline.Tables, table => table.Name == "Orders");
        var id = Assert.Single(customer.Columns, column => column.Name == "Id");
        Assert.Equal("int", id.XmlTypeName);
        Assert.False(id.AllowsNull);
        Assert.Equal(DataSetSchemaColumnMapping.Element, id.Mapping);
        var displayName = Assert.Single(customer.Columns, column => column.Name == "Display Name");
        Assert.Equal("string", displayName.XmlTypeName);
        Assert.True(displayName.AllowsNull);
        Assert.Equal(DataSetSchemaColumnMapping.Attribute, Assert.Single(customer.Columns, column => column.Name == "Code").Mapping);
        Assert.Equal(DataSetSchemaColumnMapping.Hidden, Assert.Single(customer.Columns, column => column.Name == "Internal").Mapping);
        Assert.Contains(customer.Columns, column => column.Name == "literal_x0020_");
    }

    [Theory]
    [InlineData("<!DOCTYPE schema [<!ENTITY x 'unsafe'>]><schema />", DataSetSchemaOutlineUnavailableReason.Invalid)]
    [InlineData("<schema xmlns='http://www.w3.org/2001/XMLSchema'><include schemaLocation='https://invalid.example/a.xsd'/></schema>", DataSetSchemaOutlineUnavailableReason.Unsupported)]
    [InlineData("<schema xmlns='http://www.w3.org/2001/XMLSchema'/>", DataSetSchemaOutlineUnavailableReason.NotDataSet)]
    [InlineData("<broken>", DataSetSchemaOutlineUnavailableReason.Invalid)]
    public async Task RefusesUnsafeOrUnusableSchema(string schema, DataSetSchemaOutlineUnavailableReason expected)
    {
        var result = await DataSetSchemaOutlineReader.ReadAsync(schema);
        Assert.Null(result.Outline);
        Assert.Equal(expected, result.UnavailableReason);
    }

    [Theory]
    [InlineData("<xs:element ref='Other'/>")]
    [InlineData("<xs:element name='Nested'><xs:complexType><xs:sequence><xs:element name='Child' type='xs:string'/></xs:sequence></xs:complexType></xs:element>")]
    [InlineData("<xs:any/>")]
    public async Task UnsupportedColumnsNeverProducePartialOutline(string column)
    {
        var result = await DataSetSchemaOutlineReader.ReadAsync(Schema($"<xs:sequence><xs:element name='Valid' type='xs:string'/>{column}</xs:sequence>"));
        Assert.Null(result.Outline);
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task ReportsXmlTypesAndHiddenNullabilityWithoutExposingAnnotations()
    {
        var schema = Schema("""
            <xs:annotation><xs:appinfo>secret-connection-value</xs:appinfo></xs:annotation>
            <xs:sequence><xs:element name="Custom" type="model:Special" nillable="true" />
              <xs:element name="Restricted"><xs:simpleType><xs:restriction base="xs:decimal" /></xs:simpleType></xs:element>
            </xs:sequence>
            <xs:attribute name="Hidden" type="xs:string" use="prohibited" msdata:AllowDBNull="false" />
            <xs:attribute name="Unknown" type="xs:string" use="prohibited" />
            """).Replace("<xs:element name=\"Shop\"", "<xs:simpleType name=\"Special\"><xs:restriction base=\"xs:string\" /></xs:simpleType><xs:element name=\"Shop\"")
            .Replace("xmlns:model=\"urn:example\"", "xmlns:model=\"urn:example\" targetNamespace=\"urn:example\"");
        var result = await DataSetSchemaOutlineReader.ReadAsync(schema);
        var outline = Assert.IsType<DataSetSchemaOutline>(result.Outline);
        var columns = Assert.Single(outline.Tables).Columns;
        var custom = Assert.Single(columns, column => column.Name == "Custom");
        Assert.Equal("Special", custom.XmlTypeName);
        Assert.True(custom.AllowsNull);
        Assert.Equal("decimal", Assert.Single(columns, column => column.Name == "Restricted").XmlTypeName);
        Assert.False(Assert.Single(columns, column => column.Name == "Hidden").AllowsNull);
        Assert.Null(Assert.Single(columns, column => column.Name == "Unknown").AllowsNull);
        Assert.DoesNotContain("secret-connection-value", outline.ToString());
    }

    [Theory]
    [InlineData("<xs:complexType name=\"Special\"><xs:sequence><xs:element name=\"Inner\" type=\"xs:string\" /></xs:sequence></xs:complexType>")]
    [InlineData("")]
    [InlineData("<xs:simpleType name=\"Special\"><xs:restriction base=\"model:Other\" /></xs:simpleType><xs:simpleType name=\"Other\"><xs:restriction base=\"model:Special\" /></xs:simpleType>")]
    public async Task RefusesUnresolvedComplexAndCyclicNamedTypes(string declarations)
    {
        var schema = Schema("<xs:sequence><xs:element name=\"Item\" type=\"model:Special\" /></xs:sequence>")
            .Replace("<xs:element name=\"Shop\"", declarations + "<xs:element name=\"Shop\"")
            .Replace("xmlns:model=\"urn:example\"", "xmlns:model=\"urn:example\" targetNamespace=\"urn:example\"");
        var result = await DataSetSchemaOutlineReader.ReadAsync(schema);
        Assert.Null(result.Outline);
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task IdentityConstraintsMakeNullabilityUnknown()
    {
        var schema = Schema("<xs:sequence><xs:element name=\"Id\" type=\"xs:int\" minOccurs=\"0\" /></xs:sequence>")
            .Replace("</xs:choice></xs:complexType></xs:element>", "</xs:choice></xs:complexType><xs:key name=\"PrimaryKey\"><xs:selector xpath=\".//Items\" /><xs:field xpath=\"Id\" /></xs:key></xs:element>");
        var result = await DataSetSchemaOutlineReader.ReadAsync(schema);
        var outline = Assert.IsType<DataSetSchemaOutline>(result.Outline);
        Assert.Null(Assert.Single(Assert.Single(outline.Tables).Columns).AllowsNull);
    }

    [Theory]
    [InlineData("<xs:anyAttribute />")]
    [InlineData("<xs:attribute name=\"A\" type=\"xs:string\" />")]
    public async Task RootWildcardOrAttributesAreUnsupported(string attribute)
    {
        var schema = Schema("<xs:sequence />")
            .Replace("</xs:choice></xs:complexType>", "</xs:choice>" + attribute + "</xs:complexType>");
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported,
            (await DataSetSchemaOutlineReader.ReadAsync(schema)).UnavailableReason);
    }

    [Fact]
    public async Task MixedTableContentIsUnsupported()
    {
        var schema = Schema("<xs:sequence />")
            .Replace("<xs:element name=\"Items\"><xs:complexType>", "<xs:element name=\"Items\"><xs:complexType mixed=\"true\">");
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported,
            (await DataSetSchemaOutlineReader.ReadAsync(schema)).UnavailableReason);
    }

    [Theory]
    [InlineData("name=\"Shop\"", "name=\"Shop\" msdata:DataSetName=\"Other\"")]
    [InlineData("name=\"Items\"", "name=\"Items\" msdata:TableName=\"Other\"")]
    [InlineData("name=\"Id\"", "name=\"Id\" msdata:ColumnName=\"Other\"")]
    [InlineData("name=\"Id\"", "name=\"Id\" msdata:ColumnMapping=\"Attribute\"")]
    public async Task RefusesNameOverrides(string original, string replacement)
    {
        var schema = Schema("<xs:sequence><xs:element name=\"Id\" type=\"xs:int\" /></xs:sequence>")
            .Replace(original, replacement);
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported,
            (await DataSetSchemaOutlineReader.ReadAsync(schema)).UnavailableReason);
    }

    [Fact]
    public async Task RefusesAdditionalGlobalElements()
    {
        var schema = Schema("<xs:sequence />").Replace("</xs:schema>", "<xs:element name=\"Extra\" type=\"xs:string\" /></xs:schema>");
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.Unsupported,
            (await DataSetSchemaOutlineReader.ReadAsync(schema)).UnavailableReason);
    }

    [Fact]
    public async Task VisibleExplicitAllowNullIsNotGuessedFromOccurrence()
    {
        var schema = Schema("<xs:sequence><xs:element name=\"Id\" type=\"xs:int\" msdata:AllowDBNull=\"false\" minOccurs=\"0\" /></xs:sequence>");
        var outline = Assert.IsType<DataSetSchemaOutline>((await DataSetSchemaOutlineReader.ReadAsync(schema)).Outline);
        Assert.Null(Assert.Single(Assert.Single(outline.Tables).Columns).AllowsNull);
    }

    [Fact]
    public async Task LargeAndDeepInputsAreRejected()
    {
        var large = await DataSetSchemaOutlineReader.ReadAsync(new string(' ', 4 * 1024 * 1024 + 1));
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.TooLarge, large.UnavailableReason);
        var deep = string.Concat(Enumerable.Repeat("<a>", 130)) + string.Concat(Enumerable.Repeat("</a>", 130));
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.TooLarge,
            (await DataSetSchemaOutlineReader.ReadAsync(deep)).UnavailableReason);
    }

    private static string Schema(string columns) => $$"""
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:msdata="urn:schemas-microsoft-com:xml-msdata" xmlns:model="urn:example">
          <xs:element name="Shop" msdata:IsDataSet="true"><xs:complexType><xs:choice>
            <xs:element name="Items"><xs:complexType>{{columns}}</xs:complexType></xs:element>
          </xs:choice></xs:complexType></xs:element>
        </xs:schema>
        """;

    [Fact]
    public async Task ExcessiveXmlAttributesAreCountedAgainstNodeBudget()
    {
        var attributes = string.Concat(Enumerable.Range(0, 50000).Select(index => $" a{index}=\"x\""));
        var result = await DataSetSchemaOutlineReader.ReadAsync("<root" + attributes + " />");
        Assert.Equal(DataSetSchemaOutlineUnavailableReason.TooLarge, result.UnavailableReason);
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DataSetSchemaOutlineReader.ReadAsync("<x/>", cancellation.Token));
    }
}
