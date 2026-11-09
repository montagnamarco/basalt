using System.Configuration;
using System.Xml;
using Basalt.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using System.Reflection;

namespace Basalt.Tests;

public sealed class VisualBasicSettingsConfigTests
{
    [Theory]
    [InlineData("one\ttwo")]
    [InlineData("one\ntwo")]
    [InlineData("one\r\ntwo")]
    public void VisualBasicLiteralPreservesControlCharactersInAttribute(string value)
    {
        var literal = SyntaxFactory.Literal(value).ToString();
        var source = "Imports System.Configuration\r\nImports Microsoft.VisualBasic\r\nPublic Class Probe\r\n<DefaultSettingValue(" + literal + ")>\r\nPublic Property Value As String\r\nEnd Class\r\n";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(DefaultSettingValueAttribute).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = VisualBasicCompilation.Create("SettingsLiteralProbe" + Guid.NewGuid().ToString("N"),
            [VisualBasicSyntaxTree.ParseText(source)], references,
            new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var emitted = compilation.Emit(output);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var type = Assembly.Load(output.ToArray()).GetType("Probe");
        Assert.NotNull(type);
        Assert.Equal(value, type.GetProperty("Value")?.GetCustomAttribute<DefaultSettingValueAttribute>()?.Value);
    }

    [Theory]
    [InlineData("one&#x9;two", "one\ttwo")]
    [InlineData("one&#xA;two", "one\ntwo")]
    [InlineData("one&#xD;&#xA;two", "one\r\ntwo")]
    public void ControlCharactersRoundTripThroughDesignerAndConfiguration(string xmlValue, string expected)
    {
        var settings = Settings.Replace("Ada &amp; &quot;Zoë&quot;", xmlValue, StringComparison.Ordinal);
        var designer = VisualBasicSettingsDesigner.Update(settings, Designer);
        Assert.Equal(designer, VisualBasicSettingsDesigner.Update(settings, designer));
        var updated = VisualBasicSettingsConfig.Update(settings, Designer, Config("Demo.My.MySettings"), "Demo.My.MySettings");
        var document = System.Xml.Linq.XDocument.Parse(updated);
        var value = document.Root!.Element("userSettings")!.Element("Demo.My.MySettings")!
            .Elements("setting").Single(element => (string?)element.Attribute("name") == "UserName").Element("value")!.Value;
        Assert.Equal(expected, value);

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(DefaultSettingValueAttribute).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = VisualBasicCompilation.Create("SettingsControlProbe" + Guid.NewGuid().ToString("N"),
            [VisualBasicSyntaxTree.ParseText(designer.Replace("\n", "\r\n", StringComparison.Ordinal))], references,
            new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithRootNamespace("Demo"));
        using var output = new MemoryStream();
        var emitted = compilation.Emit(output);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var type = Assembly.Load(output.ToArray()).GetType("Demo.My.MySettings");
        Assert.NotNull(type);
        Assert.Equal(expected, type.GetProperty("UserName")?.GetCustomAttribute<DefaultSettingValueAttribute>()?.Value);
    }

    private const string Designer = """
        Namespace My
            <Global.System.CodeDom.Compiler.GeneratedCodeAttribute("Microsoft.VisualStudio.Editors.SettingsDesigner.SettingsSingleFileGenerator", "17.0.0.0")> _
            Partial Friend NotInheritable Class MySettings
                Inherits Global.System.Configuration.ApplicationSettingsBase
                <Global.System.Configuration.UserScopedSettingAttribute(), _
                 Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
                 Global.System.Configuration.DefaultSettingValueAttribute("Guest")> _
                Public Property UserName() As String
                    Get
                        Return CType(Me("UserName"), String)
                    End Get
                    Set
                        Me("UserName") = value
                    End Set
                End Property
                <Global.System.Configuration.ApplicationScopedSettingAttribute(), _
                 Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
                 Global.System.Configuration.DefaultSettingValueAttribute("12")> _
                Public ReadOnly Property Limit() As Integer
                    Get
                        Return CType(Me("Limit"), Integer)
                    End Get
                End Property
            End Class
        End Namespace
        """;
    private const string Settings = """
        <SettingsFile xmlns="uri:settings" CurrentProfile="(Default)"><Settings>
          <Setting Name="UserName" Type="System.String" Scope="User"><Value Profile="(Default)">Ada &amp; &quot;Zoë&quot;</Value></Setting>
          <Setting Name="NewValue" Type="System.Int64" Scope="User"><Value Profile="(Default)">9223372036854775807</Value></Setting>
          <Setting Name="Limit" Type="System.Int32" Scope="Application"><Value Profile="(Default)">42</Value></Setting>
        </Settings></SettingsFile>
        """;

    [Theory]
    [InlineData("standard", true)]
    [InlineData("singleton", true)]
    [InlineData("group-override", false)]
    [InlineData("provider-override", false)]
    [InlineData("custom-constructor", false)]
    [InlineData("custom-initializer", false)]
    [InlineData("auto-property", false)]
    [InlineData("event", false)]
    [InlineData("fake-base", false)]
    [InlineData("fake-marker", false)]
    [InlineData("handles", false)]
    [InlineData("standard-module", true)]
    [InlineData("custom-module", false)]
    [InlineData("wrapper-field", false)]
    [InlineData("wrapper-default", false)]
    [InlineData("wrapper-module", false)]
    public async Task VerifiedGroupRequiresKnownDefaultProviderAndInitialization(string scenario, bool accepted)
    {
        var source = Designer;
        if (scenario is "singleton" or "standard-module" or "custom-module" or "wrapper-field" or "wrapper-default" or "wrapper-module")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", """
                Inherits Global.System.Configuration.ApplicationSettingsBase
                Private Shared defaultInstance As MySettings = CType(Global.System.Configuration.ApplicationSettingsBase.Synchronized(New MySettings()), MySettings)
                Public Shared ReadOnly Property [Default]() As MySettings
                    Get
                        Return defaultInstance
                    End Get
                End Property
                """, StringComparison.Ordinal);
        if (scenario == "group-override")
            source = source.Replace("<Global.System.CodeDom.Compiler.GeneratedCodeAttribute", "<Global.System.Configuration.SettingsGroupNameAttribute(\"Other.Group\"), Global.System.CodeDom.Compiler.GeneratedCodeAttribute", StringComparison.Ordinal);
        if (scenario == "provider-override")
            source = source.Replace("<Global.System.CodeDom.Compiler.GeneratedCodeAttribute", "<Global.System.Configuration.SettingsProviderAttribute(GetType(Global.System.Configuration.LocalFileSettingsProvider)), Global.System.CodeDom.Compiler.GeneratedCodeAttribute", StringComparison.Ordinal);
        if (scenario == "custom-constructor")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", "Inherits Global.System.Configuration.ApplicationSettingsBase\nPublic Sub New()\nMyBase.New(\"Other\")\nEnd Sub", StringComparison.Ordinal);
        if (scenario == "custom-initializer")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", "Inherits Global.System.Configuration.ApplicationSettingsBase\nPrivate Shared current As New MySettings()", StringComparison.Ordinal);
        if (scenario == "auto-property")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", "Inherits Global.System.Configuration.ApplicationSettingsBase\nPrivate Property InitialValue As String = Initialize()\nPrivate Function Initialize() As String\nSettingsKey = \"Other\"\nReturn Nothing\nEnd Function", StringComparison.Ordinal);
        if (scenario == "event")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", "Inherits Global.System.Configuration.ApplicationSettingsBase\nPublic Event Changed As Global.System.EventHandler", StringComparison.Ordinal);
        if (scenario == "fake-base")
            source += "\nNamespace Global.System.Configuration\nPublic Class ApplicationSettingsBase\nEnd Class\nEnd Namespace\n";
        if (scenario == "fake-marker")
            source += "\nNamespace Global.System.CodeDom.Compiler\nPublic NotInheritable Class GeneratedCodeAttribute\nInherits Global.System.Attribute\nPublic Sub New(tool As String, version As String)\nEnd Sub\nEnd Class\nEnd Namespace\n";
        if (scenario == "handles")
            source = source.Replace("Inherits Global.System.Configuration.ApplicationSettingsBase", "Inherits Global.System.Configuration.ApplicationSettingsBase\nPrivate Sub Loaded(sender As Object, args As Global.System.Configuration.SettingsLoadedEventArgs) Handles Me.SettingsLoaded\nSettingsKey = \"Other\"\nEnd Sub", StringComparison.Ordinal);
        if (scenario == "wrapper-field")
            source = source.Replace("defaultInstance As MySettings =", "defaultInstance As Wrapper =", StringComparison.Ordinal);
        if (scenario == "wrapper-default")
            source = source.Replace("Property [Default]() As MySettings", "Property [Default]() As Wrapper", StringComparison.Ordinal);
        if (scenario is "standard-module" or "custom-module" or "wrapper-module")
        {
            var getter = scenario == "custom-module"
                ? "MySettings.Default.SettingsKey = \"Other\"\nReturn MySettings.Default"
                : "Return MySettings.Default";
            var returnType = scenario == "wrapper-module" ? "Wrapper" : "MySettings";
            source += "\nNamespace My\nFriend Module MySettingsProperty\nReadOnly Property Settings() As " + returnType + "\nGet\n"
                + getter + "\nEnd Get\nEnd Property\nEnd Module\nEnd Namespace\n";
        }
        if (scenario is "wrapper-field" or "wrapper-default" or "wrapper-module")
            source += "\nNamespace My\nFriend Class Wrapper\nPublic Shared Widening Operator CType(value As MySettings) As Wrapper\nvalue.SettingsKey = \"Other\"\nReturn New Wrapper()\nEnd Operator\nPublic Shared Widening Operator CType(value As Wrapper) As MySettings\nReturn Nothing\nEnd Operator\nEnd Class\nEnd Namespace\n";

        using var workspace = new AdhocWorkspace();
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(ApplicationSettingsBase).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path));
        var project = workspace.AddProject("Demo", LanguageNames.VisualBasic)
            .WithCompilationOptions(new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithRootNamespace("Demo"))
            .WithMetadataReferences(references);
        var path = Path.Combine(Path.GetTempPath(), "BasaltSettingsIdentity.vb");
        var document = project.AddDocument("Settings.Designer.vb", source, filePath: path);
        if (scenario is "wrapper-field" or "wrapper-default" or "wrapper-module")
        {
            var compilation = await document.Project.GetCompilationAsync();
            Assert.NotNull(compilation);
            var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        }

        var group = await VisualBasicSettingsDesigner.VerifiedGroupNameAsync(document.Project, path);

        Assert.Equal(accepted ? "Demo.My.MySettings" : null, group);
        if (scenario is "fake-base" or "fake-marker")
            Assert.Null(await VisualBasicSettingsDesigner.SafeProjectDesignerPathAsync(document.Project, path, source, Settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlCharacterDefaultsRequireTrustedVisualBasicConstants(bool spoofed)
    {
        var source = Designer;
        if (spoofed)
            source += "\nNamespace Global.Microsoft.VisualBasic\nPublic Module Constants\nPublic Const vbCr As String = \"wrong\"\nPublic Const vbLf As String = \"wrong\"\nPublic Const vbTab As String = \"wrong\"\nEnd Module\nEnd Namespace\n";
        var settings = Settings.Replace("Ada &amp; &quot;Zoë&quot;", "one&#xA;two", StringComparison.Ordinal);
        using var workspace = new AdhocWorkspace();
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(ApplicationSettingsBase).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path));
        var project = workspace.AddProject("Demo", LanguageNames.VisualBasic)
            .WithCompilationOptions(new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithRootNamespace("Demo"))
            .WithMetadataReferences(references);
        var path = Path.Combine(Path.GetTempPath(), "BasaltSettingsConstants.vb");
        var document = project.AddDocument("Settings.Designer.vb", source, filePath: path);

        var safePath = await VisualBasicSettingsDesigner.SafeProjectDesignerPathAsync(document.Project, path, source, settings);

        Assert.Equal(spoofed ? null : path, safePath);
    }

    [Theory]
    [InlineData("FirstCompany.App.My.MySettings")]
    [InlineData("SecondCompany.Product.My.MySettings")]
    [InlineData("Company._x0041_.My.MySettings")]
    public void UpdatesKnownDefaultsAndKeepsUnknownContent(string groupName)
    {
        var config = Config(groupName);
        var updated = VisualBasicSettingsConfig.Update(Settings, Designer, config, groupName);

        Assert.Contains("<value>Ada &amp; \"Zoë\"</value>", updated);
        Assert.Contains("<value>9223372036854775807</value>", updated);
        Assert.Contains("<value>42</value>", updated);
        Assert.Contains("<!-- retained --><setting name=\"Custom\" serializeAs=\"Xml\">", updated);
        Assert.StartsWith(config[..config.IndexOf("<userSettings>", StringComparison.Ordinal)], updated);
        Assert.EndsWith("<other value=\"unchanged\" /></configuration>", updated);

        var directory = Directory.CreateTempSubdirectory("basalt-config-map-").FullName;
        try
        {
            var machinePath = Path.Combine(directory, "machine.config");
            var configPath = Path.Combine(directory, "app.config");
            File.WriteAllText(machinePath, "<configuration />");
            File.WriteAllText(configPath, updated);
            var map = new ExeConfigurationFileMap { MachineConfigFilename = machinePath, ExeConfigFilename = configPath };
            var mapped = ConfigurationManager.OpenMappedExeConfiguration(map, ConfigurationUserLevel.None);
            var user = Assert.IsType<ClientSettingsSection>(mapped.GetSection("userSettings/" + XmlConvert.EncodeLocalName(groupName)));
            Assert.Equal("Ada & \"Zoë\"", user.Settings.Get("UserName").Value.ValueXml.InnerText);
            Assert.Equal("9223372036854775807", user.Settings.Get("NewValue").Value.ValueXml.InnerText);
            var application = Assert.IsType<ClientSettingsSection>(mapped.GetSection("applicationSettings/" + XmlConvert.EncodeLocalName(groupName)));
            Assert.Equal("42", application.Settings.Get("Limit").Value.ValueXml.InnerText);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RemovedKnownSettingIsDeletedWithoutDeletingUnknownEntries()
    {
        var withoutUserName = Settings.Replace("<Setting Name=\"UserName\" Type=\"System.String\" Scope=\"User\"><Value Profile=\"(Default)\">Ada &amp; &quot;Zoë&quot;</Value></Setting>", "", StringComparison.Ordinal);
        var updated = VisualBasicSettingsConfig.Update(withoutUserName, Designer, Config("Demo.My.MySettings"), "Demo.My.MySettings");
        Assert.DoesNotContain("name=\"UserName\"", updated);
        Assert.Contains("name=\"Custom\"", updated);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void AllTextOutsideOwnedValueAndInsertionSpansIsPreserved(string newline)
    {
        const string groupName = "Demo.My.MySettings";
        var original = Config(groupName).Replace("\n", newline, StringComparison.Ordinal);
        var addition = newline + "    <setting name=\"NewValue\" serializeAs=\"String\">"
            + newline + "      <value>9223372036854775807</value>" + newline + "    </setting>";
        var expected = original.Replace("<value>Guest</value>", "<value>Ada &amp; \"Zoë\"</value>", StringComparison.Ordinal)
            .Replace("<value>12</value>", "<value>42</value>", StringComparison.Ordinal)
            .Replace("</" + groupName + "></userSettings>", addition + "</" + groupName + "></userSettings>", StringComparison.Ordinal);

        Assert.Equal(expected, VisualBasicSettingsConfig.Update(Settings, Designer, original, groupName));
    }

    [Theory]
    [InlineData("configSource=\"external.config\"")]
    [InlineData("configProtectionProvider=\"Protected\"")]
    public void IndirectOrProtectedSectionIsRefused(string attribute)
    {
        var config = Config("Demo.My.MySettings").Replace("<Demo.My.MySettings>", "<Demo.My.MySettings " + attribute + ">", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => VisualBasicSettingsConfig.Update(Settings, Designer, config, "Demo.My.MySettings"));
    }

    [Fact]
    public void DuplicateSettingAndCustomHandlersAreRefused()
    {
        var config = Config("Demo.My.MySettings");
        var duplicate = config.Replace("<!-- retained -->", "<setting name=\"username\" serializeAs=\"String\"><value>x</value></setting><!-- retained -->", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => VisualBasicSettingsConfig.Update(Settings, Designer, duplicate, "Demo.My.MySettings"));
        var custom = config.Replace("System.Configuration.ClientSettingsSection", "Custom.Handler", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => VisualBasicSettingsConfig.Update(Settings, Designer, custom, "Demo.My.MySettings"));
    }

    [Fact]
    public void CaseOnlyDifferencesInConfigurationOrSettingsNamesAreRefused()
    {
        var config = Config("Demo.My.MySettings");
        var differentCase = config.Replace("name=\"UserName\"", "name=\"username\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => VisualBasicSettingsConfig.Update(Settings, Designer, differentCase, "Demo.My.MySettings"));
        var renamed = Settings.Replace("Name=\"UserName\"", "Name=\"username\"", StringComparison.Ordinal);
        var missingEntry = config.Replace("<setting name=\"UserName\" serializeAs=\"String\">\n  <value>Guest</value>\n</setting>", "", StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"UserName\"", missingEntry);
        Assert.Throws<InvalidDataException>(() => VisualBasicSettingsConfig.Update(renamed, Designer, missingEntry, "Demo.My.MySettings"));
    }

    private static string Config(string groupName)
    {
        var encodedName = XmlConvert.EncodeLocalName(groupName);
        return $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration><configSections>
          <sectionGroup name="userSettings" type="System.Configuration.UserSettingsGroup, System.Configuration.ConfigurationManager"><section name="{{encodedName}}" type="System.Configuration.ClientSettingsSection, System.Configuration.ConfigurationManager" allowExeDefinition="MachineToLocalUser" requirePermission="false" /></sectionGroup>
          <sectionGroup name="applicationSettings" type="System.Configuration.ApplicationSettingsGroup, System.Configuration.ConfigurationManager"><section name="{{encodedName}}" type="System.Configuration.ClientSettingsSection, System.Configuration.ConfigurationManager" requirePermission="false" /></sectionGroup>
        </configSections><userSettings><{{encodedName}}><setting name="UserName" serializeAs="String">
          <value>Guest</value>
        </setting><!-- retained --><setting name="Custom" serializeAs="Xml">
          <value><x /></value>
        </setting></{{encodedName}}></userSettings><applicationSettings><{{encodedName}}><setting name="Limit" serializeAs="String">
          <value>12</value>
        </setting></{{encodedName}}></applicationSettings><other value="unchanged" /></configuration>
        """;
    }
}
