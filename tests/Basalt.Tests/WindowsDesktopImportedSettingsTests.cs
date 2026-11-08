using System.Diagnostics;
using Basalt.Workspace;
using Basalt.Workspace.Immediate;

namespace Basalt.Tests;

public sealed class WindowsDesktopImportedSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-imported-desktop-").FullName;

    [Theory]
    [InlineData("<UseWindowsForms>true</UseWindowsForms>")]
    [InlineData("<TargetFramework>net10.0-windows</TargetFramework>")]
    public void NearestDirectoryBuildPropsCanDeclareTheDesktopProject(string setting)
    {
        Write("Directory.Build.props", $"<Project><PropertyGroup>{setting}</PropertyGroup></Project>");
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
    }

    [Fact]
    public void ACloserDirectoryBuildPropsShadowsTheParentFile()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
        Write("App/Directory.Build.props", "<Project />");
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        Assert.False(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
    }

    [Theory]
    [InlineData("Shared\\Desktop.props")]
    [InlineData("$(MSBuildThisFileDirectory)Shared/Desktop.props")]
    public void DirectoryBuildPropsCanImportSharedDesktopSettings(string import)
    {
        Write("Shared/Desktop.props", "<Project><PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
        Write("Directory.Build.props", $"<Project><Import Project=\"{import}\" /></Project>");
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
    }

    [Fact]
    public void LiteralProjectImportsAreInspectedAndCyclesTerminate()
    {
        Write("Shared/First.props", "<Project><Import Project=\"Second.props\" /></Project>");
        Write("Shared/Second.props", "<Project><Import Project=\"First.props\" /><PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"../Shared/First.props\" /></Project>");

        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
        Write("Shared/Second.props", "<Project><Import Project=\"First.props\" /></Project>");
        Assert.False(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
    }

    [Fact]
    public void AReferencedLibraryCanInheritDesktopSettings()
    {
        Write("Lib/Directory.Build.props", "<Project><PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
        Write("Lib/Library.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var project = Write("App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><ProjectReference Include="../Lib/Library.vbproj" /></ItemGroup>
            </Project>
            """);

        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
    }

    [Fact]
    public async Task AnInheritedWindowsFormsProjectBuildsWithoutChangingItsInputs()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the real Windows Forms framework.");

        var props = Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0-windows</TargetFramework>
                <UseWindowsForms>true</UseWindowsForms>
              </PropertyGroup>
            </Project>
            """);
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
        Write("App/Program.vb", """
            Module Program
                Sub Main()
                    System.Console.WriteLine(GetType(System.Windows.Forms.Form).FullName)
                End Sub
            End Module
            """);
        var originalProject = await File.ReadAllBytesAsync(project);
        var originalProps = await File.ReadAllBytesAsync(props);
        var builder = new MsBuildBuildService();
        var output = new System.Text.StringBuilder();
        builder.OutputReceived += (_, line) =>
        {
            lock (output)
            {
                output.AppendLine(line);
            }
        };

        var result = await builder.BuildAsync(project);

        Assert.True(result.Succeeded, output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "App/bin/basalt/Debug/net10.0/App.dll")), output.ToString());
        Assert.Equal(originalProject, await File.ReadAllBytesAsync(project));
        Assert.Equal(originalProps, await File.ReadAllBytesAsync(props));

        var startInfo = new ProcessStartInfo("dotnet");
        startInfo.ArgumentList.Add(Assert.IsType<string>(result.OutputAssemblyPath));
        var execution = await ChildProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(30));

        Assert.False(execution.TimedOut);
        Assert.Equal(0, execution.ExitCode);
        Assert.Equal("System.Windows.Forms.Form", execution.Output.Trim());
    }

    [Fact]
    public async Task DefaultVisualBasicFormsAreReusedAndRecreatedAfterDisposal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the real Windows Forms framework.");

        Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0-windows</TargetFramework>
                <UseWindowsForms>true</UseWindowsForms>
                <MyType>WindowsFormsWithCustomSubMain</MyType>
              </PropertyGroup>
            </Project>
            """);
        var project = Write("App/App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
        Write("App/Program.vb", """
            Module Program
                Sub Main()
                    Dim first = My.Forms.SecondForm
                    System.Console.WriteLine(Object.ReferenceEquals(first, My.Forms.SecondForm))
                    first.Dispose()
                    System.Console.WriteLine(Object.ReferenceEquals(first, My.Forms.SecondForm))
                    My.Forms.SecondForm.Dispose()
                End Sub
            End Module

            Public Class SecondForm
                Inherits System.Windows.Forms.Form
            End Class
            """);
        var builder = new MsBuildBuildService();
        var output = new System.Text.StringBuilder();
        builder.OutputReceived += (_, line) =>
        {
            lock (output)
            {
                output.AppendLine(line);
            }
        };

        var result = await builder.BuildAsync(project);

        Assert.True(result.Succeeded, output.ToString());
        var startInfo = new ProcessStartInfo("dotnet");
        startInfo.ArgumentList.Add(Assert.IsType<string>(result.OutputAssemblyPath));
        var execution = await ChildProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(30));

        Assert.False(execution.TimedOut);
        Assert.Equal(0, execution.ExitCode);
        Assert.Equal(["True", "False"], execution.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAndRestoreUseOnePhysicalIdentityForASymlinkedSolution(bool restoreOnly)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating directory links requires an optional Windows privilege.");

        Write("Real/Lib/Lib.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write("Real/App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.vbproj" /></ItemGroup>
            </Project>
            """);
        var solution = Write("Real/Workspace.slnx", """
            <Solution>
              <Project Path="App/App.vbproj" />
              <Project Path="Lib/Lib.vbproj" />
            </Solution>
            """);
        var alias = Path.Combine(_root, "Alias");
        Directory.CreateSymbolicLink(alias, Path.Combine(_root, "Real"));
        var builder = new MsBuildBuildService();
        var linkedSolution = Path.Combine(alias, "Workspace.slnx");

        var result = restoreOnly
            ? await builder.RestoreAsync(linkedSolution)
            : await builder.BuildAsync(linkedSolution);

        var startInfo = Assert.IsType<ProcessStartInfo>(builder.LastStartInfo);
        Assert.Equal(PathIdentity.Canonical(solution), startInfo.ArgumentList[1]);
        Assert.Equal(Path.GetDirectoryName(PathIdentity.Canonical(solution)), startInfo.WorkingDirectory);
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Fact]
    public async Task AProjectFileLinkRetainsItsProjectName()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating file links requires an optional Windows privilege.");

        var original = Write("Stored/Original.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write("Linked/Marker.vb", "Public Class Marker\nEnd Class");
        var project = Path.Combine(_root, "Linked", "Alias.vbproj");
        File.CreateSymbolicLink(project, original);
        var builder = new MsBuildBuildService();

        var result = await builder.BuildAsync(project);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal("Alias.dll", Path.GetFileName(result.OutputAssemblyPath));
        Assert.Equal("Alias.vbproj", Path.GetFileName(builder.LastStartInfo!.ArgumentList[1]));
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);

        return path;
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }
}
