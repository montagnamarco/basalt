using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Avalonia.Headless.XUnit;
using Basalt.Workspace;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class WindowsDesktopSettingsCompatibilityTests
{
    [AvaloniaFact]
    public async Task VisualBasicGeneratedSettingsCompileAndReadUserProperty()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the real WinForms runtime.");
        WindowsDesktopSamples.RequireSources();

        var root = Directory.CreateTempSubdirectory("basalt-vb-settings-").FullName;
        try
        {
            var sources = new Dictionary<string, string>
            {
                ["SettingsApp.vbproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>WinExe</OutputType>
                        <TargetFramework>net8.0-windows</TargetFramework>
                        <UseWindowsForms>true</UseWindowsForms>
                        <RootNamespace>SettingsApp</RootNamespace>
                        <StartupObject>SettingsApp.SettingsProbe</StartupObject>
                      </PropertyGroup>
                    </Project>
                    """,
                ["My Project/Settings.Designer.vb"] = """
                    Namespace My
                        <Global.System.Runtime.CompilerServices.CompilerGeneratedAttribute(), _
                         Global.System.CodeDom.Compiler.GeneratedCodeAttribute("Microsoft.VisualStudio.Editors.SettingsDesigner.SettingsSingleFileGenerator", "17.0.0.0")> _
                        Partial Friend NotInheritable Class MySettings
                            Inherits Global.System.Configuration.ApplicationSettingsBase

                            Private Shared defaultInstance As MySettings = CType(Global.System.Configuration.ApplicationSettingsBase.Synchronized(New MySettings()), MySettings)

                            Public Shared ReadOnly Property [Default]() As MySettings
                                Get
                                    Return defaultInstance
                                End Get
                            End Property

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
                        End Class

                        <Global.Microsoft.VisualBasic.HideModuleNameAttribute(), _
                         Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
                         Global.System.Runtime.CompilerServices.CompilerGeneratedAttribute()> _
                        Friend Module MySettingsProperty
                            ReadOnly Property Settings() As Global.SettingsApp.My.MySettings
                                Get
                                    Return Global.SettingsApp.My.MySettings.Default
                                End Get
                            End Property
                        End Module
                    End Namespace
                    """,
                ["SettingsProbe.vb"] = """
                    Public Module SettingsProbe
                        Public Sub Main()
                        End Sub

                        Public Function ReadUserName() As String
                            Return My.Settings.UserName
                        End Function

                        Public Sub WriteUserName(value As String)
                            My.Settings.UserName = value
                        End Sub
                    End Module
                    """
            };

            foreach (var (relativePath, contents) in sources)
            {
                var path = Path.Combine(root, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, contents);
            }

            var originalBytes = sources.Keys.ToDictionary(
                relativePath => Path.Combine(root, relativePath),
                relativePath => File.ReadAllBytes(Path.Combine(root, relativePath)));
            var builder = new MsBuildBuildService();
            var output = new StringBuilder();
            builder.OutputReceived += (_, line) =>
            {
                lock (output)
                    output.AppendLine(line);
            };

            var projectPath = Path.Combine(root, "SettingsApp.vbproj");
            var build = await Task.Run(() => builder.BuildAsync(projectPath));
            foreach (var (path, bytes) in originalBytes)
                Assert.Equal(bytes, File.ReadAllBytes(path));

            Assert.True(build.Succeeded, output.ToString());
            var assemblyPath = Assert.IsType<string>(build.OutputAssemblyPath);
            var outputDirectory = Path.GetDirectoryName(assemblyPath)!;
            var loadContext = new SampleLoadContext(outputDirectory);
            try
            {
                var assembly = loadContext.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
                Assert.Equal("SettingsApp", assembly.GetName().Name);
                var settingsType = assembly.GetType("SettingsApp.My.MySettings");
                Assert.True(settingsType is not null, output.ToString());
                var settingsBase = settingsType.BaseType;
                Assert.NotNull(settingsBase);
                Assert.Equal(
                    Path.GetFullPath(Path.Combine(outputDirectory, "System.Configuration.ConfigurationManager.dll")),
                    settingsBase.Assembly.Location);

                var probeType = assembly.GetType("SettingsApp.SettingsProbe");
                Assert.NotNull(probeType);
                var readUserName = probeType.GetMethod("ReadUserName", BindingFlags.Public | BindingFlags.Static);
                var writeUserName = probeType.GetMethod("WriteUserName", BindingFlags.Public | BindingFlags.Static);
                Assert.NotNull(readUserName);
                Assert.NotNull(writeUserName);
                Assert.Equal("Guest", readUserName.Invoke(null, null));
                writeUserName.Invoke(null, ["Ada"]);
                Assert.Equal("Ada", readUserName.Invoke(null, null));
            }
            finally
            {
                loadContext.Unload();
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private sealed class SampleLoadContext(string outputDirectory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var fileName = assemblyName.Name + ".dll";
            var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            if (File.Exists(Path.Combine(runtimeDirectory, fileName)))
                return null;

            var dependencyPath = Path.Combine(outputDirectory, fileName);
            if (File.Exists(dependencyPath))
                return LoadFromAssemblyPath(Path.GetFullPath(dependencyPath));

            if (assemblyName.Name?.EndsWith(".resources", StringComparison.Ordinal) == true)
                return null;

            throw new FileNotFoundException($"Sample dependency was not copied to the output: {assemblyName.Name}");
        }
    }
}
