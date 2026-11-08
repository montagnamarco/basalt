using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Avalonia.Headless.XUnit;
using Basalt.Workspace;
using Forms = System.Windows.Forms;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class WindowsDesktopApplicationFrameworkTests
{
    [AvaloniaFact]
    public async Task VisualBasicApplicationFrameworkRunsTheMainFormAndLifecycleEvents()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the real WinForms runtime.");
        WindowsDesktopSamples.RequireSources();

        var root = Directory.CreateTempSubdirectory("basalt-vb-application-").FullName;
        try
        {
            var sources = new Dictionary<string, string>
            {
                ["OriginalWinForms.vbproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>WinExe</OutputType>
                        <TargetFramework>net8.0-windows</TargetFramework>
                        <UseWindowsForms>true</UseWindowsForms>
                        <MyType>WindowsForms</MyType>
                        <StartupObject>OriginalWinForms.My.MyApplication</StartupObject>
                        <RootNamespace>OriginalWinForms</RootNamespace>
                      </PropertyGroup>
                    </Project>
                    """,
                ["My Project/Application.Designer.vb"] = """
                    Namespace My
                        Partial Friend Class MyApplication
                            Inherits Global.Microsoft.VisualBasic.ApplicationServices.WindowsFormsApplicationBase

                            Public Sub New()
                                MyBase.New(Global.Microsoft.VisualBasic.ApplicationServices.AuthenticationMode.Windows)
                                Me.IsSingleInstance = False
                                Me.EnableVisualStyles = True
                                Me.SaveMySettingsOnExit = True
                                Me.ShutdownStyle = Global.Microsoft.VisualBasic.ApplicationServices.ShutdownMode.AfterMainFormCloses
                            End Sub

                            Protected Overrides Sub OnCreateMainForm()
                                Me.MainForm = Global.OriginalWinForms.Form1
                            End Sub
                        End Class
                    End Namespace
                    """,
                ["My Project/ApplicationEvents.vb"] = """
                    Namespace My
                        Partial Friend Class MyApplication
                            Private Sub Application_Startup(sender As Object, e As Global.Microsoft.VisualBasic.ApplicationServices.StartupEventArgs) Handles Me.Startup
                                Global.OriginalWinForms.Lifecycle.Events.Add("Startup")
                            End Sub

                            Private Sub Application_Shutdown(sender As Object, e As Global.System.EventArgs) Handles Me.Shutdown
                                Global.OriginalWinForms.Lifecycle.Events.Add("Shutdown")
                            End Sub
                        End Class
                    End Namespace
                    """,
                ["Form1.vb"] = """
                    Public Module Lifecycle
                        Public ReadOnly Events As New Global.System.Collections.Generic.List(Of String)()
                    End Module

                    Public Class Form1
                        Inherits Global.System.Windows.Forms.Form

                        Protected Overrides Sub OnShown(e As Global.System.EventArgs)
                            MyBase.OnShown(e)
                            Lifecycle.Events.Add("Shown")
                            Me.BeginInvoke(New Global.System.Action(AddressOf Me.Close))
                        End Sub
                    End Class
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
            var projectPath = Path.Combine(root, "OriginalWinForms.vbproj");
            var builder = new MsBuildBuildService();
            var output = new StringBuilder();
            builder.OutputReceived += (_, line) =>
            {
                lock (output)
                    output.AppendLine(line);
            };

            var build = await Task.Run(() => builder.BuildAsync(projectPath));
            Assert.True(build.Succeeded, output.ToString());

            var assemblyPath = Assert.IsType<string>(build.OutputAssemblyPath);
            var visualBasicForms = AssemblyLoadContext.Default.Assemblies
                .FirstOrDefault(candidate => candidate.GetName().Name == "Microsoft.VisualBasic.Forms");
            if (visualBasicForms is null)
            {
                var dependencyPath = Path.Combine(Path.GetDirectoryName(assemblyPath)!, "Microsoft.VisualBasic.Forms.dll");
                AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(dependencyPath));
            }

            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
            var entryPoint = assembly.EntryPoint;
            Assert.NotNull(entryPoint);
            RunEntryPoint(entryPoint);

            var lifecycle = assembly.GetType("OriginalWinForms.Lifecycle");
            Assert.NotNull(lifecycle);
            var eventsField = lifecycle.GetField("Events", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(eventsField);
            var events = Assert.IsType<List<string>>(eventsField.GetValue(null));
            Assert.Equal(new[] { "Startup", "Shown", "Shutdown" }, events);

            foreach (var (path, bytes) in originalBytes)
                Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    private static void RunEntryPoint(MethodInfo entryPoint)
    {
        var applicationType = typeof(Forms.Application);
        var visualStylesProperty = applicationType.GetProperty(
            "PortableVisualStylesRequested", BindingFlags.NonPublic | BindingFlags.Static);
        var textRenderingProperty = applicationType.GetProperty(
            "UseCompatibleTextRendering", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(visualStylesProperty);
        Assert.NotNull(textRenderingProperty);

        var visualStyles = Assert.IsType<bool>(visualStylesProperty.GetValue(null));
        var textRendering = Assert.IsType<bool>(textRenderingProperty.GetValue(null));
        var highDpiMode = Forms.Application.HighDpiMode;
        try
        {
            entryPoint.Invoke(null, [Array.Empty<string>()]);
        }
        finally
        {
            visualStylesProperty.SetValue(null, visualStyles);
            Forms.Application.SetHighDpiMode(highDpiMode);
            Forms.Application.SetCompatibleTextRenderingDefault(textRendering);
        }
    }
}
