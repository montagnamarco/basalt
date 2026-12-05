using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Platform;

namespace Basalt.Designer;

public sealed record NewSolutionResult(
    string SolutionPath,
    string ProjectPath,
    string? MainWindowXamlPath)
{
    public string? MainFormDesignerPath { get; init; }
}

/// <summary>Kind of application to generate.</summary>
public enum ProjectTemplate
{
    /// <summary>Avalonia application with a main window ready to be designed.</summary>
    AvaloniaApp,

    /// <summary>Windows Forms API application hosted by Basalt on each desktop platform.</summary>
    WinFormsApp,

    /// <summary>Command-line application.</summary>
    ConsoleApp,

    /// <summary>Class library.</summary>
    ClassLibrary,

    /// <summary>HTTP service exposing JSON endpoints.</summary>
    WebApi,

    /// <summary>Web application built from page-based Razor views.</summary>
    RazorPages,

    /// <summary>Web application with controllers and views.</summary>
    Mvc,

    /// <summary>Minimal web application serving a single page.</summary>
    WebApp,

    /// <summary>A test project, with xunit and a test to start from.</summary>
    TestProject,

    /// <summary>
    /// A Blazor application whose components are written in Visual Basic.
    /// </summary>
    /// <remarks>
    /// The .vbrazor components are compiled by the same generator the views
    /// use, so this needs no runtime of its own — only the reference and a
    /// component to start from.
    /// </remarks>
    Blazor,

    /// <summary>Avalonia application targeting .NET 11.</summary>
    AvaloniaAppNet11,

    /// <summary>Portable Windows Forms application targeting .NET 11.</summary>
    WinFormsAppNet11,

    /// <summary>Visual Basic Razor Pages application targeting .NET 11.</summary>
    RazorPagesNet11,

    /// <summary>Visual Basic MVC application targeting .NET 11.</summary>
    MvcNet11,

    /// <summary>Visual Basic Blazor application targeting .NET 11.</summary>
    BlazorNet11
}

/// <summary>Which templates produce a web project.</summary>
internal static class ProjectTemplateExtensions
{
    public static bool IsWeb(this ProjectTemplate template) =>
        template is ProjectTemplate.WebApi
                 or ProjectTemplate.RazorPages
                 or ProjectTemplate.Mvc
                 or ProjectTemplate.WebApp
                 or ProjectTemplate.Blazor;

    /// <summary>
    /// Whether the template needs the Visual Basic Razor compiler.
    /// </summary>
    /// <remarks>
    /// Blazor as well as the view-based templates: a .vbrazor component is
    /// compiled by the same generator, so the reference is the same one.
    /// </remarks>
    public static bool UsesViews(this ProjectTemplate template) =>
        template is ProjectTemplate.RazorPages
                 or ProjectTemplate.Mvc
                 or ProjectTemplate.Blazor
                 or ProjectTemplate.RazorPagesNet11
                 or ProjectTemplate.MvcNet11
                 or ProjectTemplate.BlazorNet11;
}

/// <summary>
/// Generates a ready-to-build solution in VB.NET.
///
/// The files are written directly instead of invoking "dotnet new" because the
/// official Avalonia templates for VB.NET do not exist, and because this way
/// the generated structure stays identical across the three platforms.
/// </summary>
public static partial class SolutionTemplates
{
    public static async Task<NewSolutionResult> CreateAsync(
        string parentDirectory,
        string solutionName,
        ProjectTemplate template,
        CancellationToken ct = default,
        BasaltWinFormsReference? winForms = null,
        string? projectName = null,
        bool placeProjectInSolutionDirectory = false)
    {
        var (baseTemplate, targetFramework) = template switch
        {
            ProjectTemplate.AvaloniaAppNet11 => (ProjectTemplate.AvaloniaApp, "net11.0"),
            ProjectTemplate.WinFormsAppNet11 => (ProjectTemplate.WinFormsApp, "net11.0"),
            ProjectTemplate.RazorPagesNet11 => (ProjectTemplate.RazorPages, "net11.0"),
            ProjectTemplate.MvcNet11 => (ProjectTemplate.Mvc, "net11.0"),
            ProjectTemplate.BlazorNet11 => (ProjectTemplate.Blazor, "net11.0"),
            _ => (template, "net10.0")
        };

        // The project is usually named after the solution, the way a brand
        // new solution's first project always is; the dialog lets that be
        // edited separately, the way Visual Studio's "Solution name" field
        // does, so a caller that wants the two apart passes this.
        var project = string.IsNullOrWhiteSpace(projectName) ? solutionName : projectName;

        var root = Path.Combine(parentDirectory, solutionName);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"The folder '{solutionName}' already exists and is not empty.");

        var requiresRazor = baseTemplate.UsesViews();
        var razorPackages = requiresRazor ? BundledRazorPackages.TryFind(baseTemplate) : null;
        var razorSources = requiresRazor && razorPackages is null ? RazorVbRoot(baseTemplate) : null;
        if (requiresRazor && razorPackages is null && razorSources is null)
            throw new IOException(Localizer.Get(StringKeys.NewSolutionRazorSupportUnavailable));

        if (baseTemplate == ProjectTemplate.WinFormsApp)
            winForms = (winForms ?? BasaltWinFormsReference.Current()).Require();

        // Normally the project sits in its own subfolder, the way Visual
        // Studio lays a solution out; "Place solution and project in the
        // same directory" collapses that extra level.
        var projectDirectory = placeProjectInSolutionDirectory
            ? root
            : Path.Combine(root, project);
        Directory.CreateDirectory(projectDirectory);

        var projectPath = Path.Combine(projectDirectory, $"{project}.vbproj");
        var razorSupport = VbHtmlSupport(baseTemplate, projectDirectory, razorPackages, razorSources);
        var winFormsSupport = baseTemplate == ProjectTemplate.WinFormsApp
            ? WinFormsSupport(projectDirectory, winForms!)
            : "";

        await File.WriteAllTextAsync(
            projectPath, ProjectFile(baseTemplate, targetFramework, winFormsSupport, razorSupport), ct).ConfigureAwait(false);

        string? mainWindowXaml = null;
        string? mainFormDesigner = null;

        switch (baseTemplate)
        {
            case ProjectTemplate.AvaloniaApp:
                mainWindowXaml = await WriteAvaloniaAppAsync(
                    projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.WinFormsApp:
                mainFormDesigner = await WriteWinFormsAppAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.ConsoleApp:
                await WriteConsoleAppAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.ClassLibrary:
                await WriteClassLibraryAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.TestProject:
                await WriteTestProjectAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.WebApi:
                await WriteWebApiAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.WebApp:
                await WriteWebAppAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.RazorPages:
                await WriteRazorPagesAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.Mvc:
                await WriteMvcAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;

            case ProjectTemplate.Blazor:
                await WriteBlazorAsync(projectDirectory, project, ct).ConfigureAwait(false);
                break;
        }

        var solutionPath = Path.Combine(root, $"{solutionName}.sln");
        var relativeProjectPath = placeProjectInSolutionDirectory
            ? Path.GetFileName(projectPath)
            : $"{project}{Path.DirectorySeparatorChar}{Path.GetFileName(projectPath)}";
        await File.WriteAllTextAsync(
            solutionPath,
            SolutionFile(project, relativeProjectPath),
            ct).ConfigureAwait(false);

        return new NewSolutionResult(solutionPath, projectPath, mainWindowXaml)
        {
            MainFormDesignerPath = mainFormDesigner,
        };
    }

    /// <summary>Returns the reason a template cannot create a buildable project, if support is missing.</summary>
    public static string? MissingTemplateSupportMessage(ProjectTemplate template)
    {
        if (template is ProjectTemplate.WinFormsApp or ProjectTemplate.WinFormsAppNet11)
            return BasaltWinFormsReference.Current().IsAvailable
                ? null
                : Localizer.Get(StringKeys.NewSolutionWinFormsSupportUnavailable);

        return HasRequiredRazorSupport(template)
            ? null
            : Localizer.Get(StringKeys.NewSolutionRazorSupportUnavailable);
    }

    /// <summary>
    /// Writes a test project.
    ///
    /// One passing test rather than an empty class: a new project that runs
    /// and shows a green result proves the setup works, which an empty one
    /// leaves the user to find out for themselves.
    /// </summary>
    private static async Task WriteTestProjectAsync(
        string directory, string name, CancellationToken ct)
    {
        var source = """
              Imports Xunit

              Public Class CalculatorTests

                  <Fact>
                  Public Sub AddsTwoNumbers()
                      Assert.Equal(4, Add(2, 2))
                  End Sub

                  <Theory>
                  <InlineData(1, 1, 2)>
                  <InlineData(2, 3, 5)>
                  <InlineData(-1, 1, 0)>
                  Public Sub AddsTheseNumbersToo(a As Integer, b As Integer, expected As Integer)
                      Assert.Equal(expected, Add(a, b))
                  End Sub

                  Private Function Add(a As Integer, b As Integer) As Integer
                      Return a + b
                  End Function

              End Class

              """;

        await File.WriteAllTextAsync(
            Path.Combine(directory, "CalculatorTests.vb"), source, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a Blazor application whose components are Visual Basic.
    /// </summary>
    /// <remarks>
    /// A .vbrazor component and the two calls that host it. Nothing else is
    /// needed: the components are compiled by the same generator the views
    /// use, so the project carries a package reference and no runtime of its
    /// own.
    /// </remarks>
    private static async Task WriteBlazorAsync(
        string projectDirectory, string name, CancellationToken ct)
    {
        var components = Path.Combine(projectDirectory, "Components");

        Directory.CreateDirectory(components);

        await File.WriteAllTextAsync(
            Path.Combine(components, "Home.vbrazor"), $"""
            @Page "/"

            <h1>@Titolo</h1>

            <p>Conteggio: @count</p>

            <button onclick="@AddressOf Incrementa">Aggiungi</button>

            @Functions
                <Global.Microsoft.AspNetCore.Components.Parameter>
                Public Property Titolo As String = "{name}"

                Private count As Integer

                Private Sub Incrementa()
                    count += 1
                End Sub
            @End Functions

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "Program.vb"), $"""
            Imports Microsoft.AspNetCore.Builder
            Imports Microsoft.Extensions.DependencyInjection

            Public Module Program

                Public Sub Main(args As String())
                    Dim builder = WebApplication.CreateBuilder(args)

                    builder.Services.AddRazorComponents()

                    Dim app = builder.Build()

                    app.UseAntiforgery()
                    app.MapRazorComponents(Of Global.Components.Home)()

                    app.Run()
                End Sub

            End Module

            """, ct).ConfigureAwait(false);
    }

    private static string ProjectFile(ProjectTemplate template, string targetFramework,
        string winFormsSupport, string razorSupport)
    {
        var outputType = template switch
        {
            ProjectTemplate.AvaloniaApp or ProjectTemplate.WinFormsApp => "WinExe",
            ProjectTemplate.ConsoleApp => "Exe",
            _ => "Library"
        };

        var avaloniaPackages = template == ProjectTemplate.AvaloniaApp
            ? """

              <ItemGroup>
                <PackageReference Include="Avalonia" Version="12.1.1" />
                <PackageReference Include="Avalonia.Desktop" Version="12.1.1" />
                <PackageReference Include="Avalonia.Themes.Fluent" Version="12.1.1" />
              </ItemGroup>
            """
            : "";

        // A test project needs the runner as well as the framework: without
        // Test.Sdk the tests compile and nothing discovers them.
        var testPackages = template == ProjectTemplate.TestProject
            ? """

              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit.v3" Version="3.2.2" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            """
            : "";

        // A web project uses the Web SDK, which brings in the ASP.NET Core
        // framework reference and the launch settings a server needs.
        var sdk = template.IsWeb() ? "Microsoft.NET.Sdk.Web" : "Microsoft.NET.Sdk";

        // The Web SDK infers the output type; stating it would fight the SDK.
        var outputTypeElement = template.IsWeb()
            ? ""
            : $"\n    <OutputType>{outputType}</OutputType>";

        // An empty RootNamespace: VB prepends it to the Namespace declared in
        // the files, which would otherwise produce doubled-up type names.
        return $"""
            <Project Sdk="{sdk}" TreatAsLocalProperty="RestoreAdditionalProjectSources">

              <PropertyGroup>{outputTypeElement}
                <TargetFramework>{targetFramework}</TargetFramework>
                <Nullable>enable</Nullable>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            {avaloniaPackages}{testPackages}{razorSupport}{winFormsSupport}
            </Project>
            """;
    }

    /// <summary>Writes an HTTP service exposing JSON endpoints.</summary>
    private static async Task WriteWebApiAsync(
        string directory, string name, CancellationToken ct)
    {
        var code = $$"""
              Imports Microsoft.AspNetCore.Builder
              Imports Microsoft.AspNetCore.Http

              Namespace {{name}}

                  Public Class WeatherForecast
                      ' Square brackets let a reserved word be used as a name.
                      Public Property [Date] As DateOnly
                      Public Property TemperatureC As Integer
                      Public Property Summary As String = ""

                      Public ReadOnly Property TemperatureF As Integer
                          Get
                              Return 32 + CInt(TemperatureC / 0.5556)
                          End Get
                      End Property
                  End Class

                  Module Program

                      Private ReadOnly Summaries As String() =
                          {"Freezing", "Chilly", "Mild", "Warm", "Sweltering"}

                      Sub Main(args As String())
                          Dim builder = WebApplication.CreateBuilder(args)
                          Dim app = builder.Build()

                          app.MapGet("/weatherforecast", Function()
                                                             Return Enumerable.Range(1, 5).
                                                                 Select(Function(i) New WeatherForecast With {
                                                                     .Date = DateOnly.FromDateTime(DateTime.Now.AddDays(i)),
                                                                     .TemperatureC = Random.Shared.Next(-20, 55),
                                                                     .Summary = Summaries(Random.Shared.Next(Summaries.Length))
                                                                 }).ToArray()
                                                         End Function)

                          app.Run()
                      End Sub

                  End Module

              End Namespace

              """;

        await File.WriteAllTextAsync(
            Path.Combine(directory, "Program.vb"), code, ct)
            .ConfigureAwait(false);

        await WriteWebSupportFilesAsync(directory, name, ct).ConfigureAwait(false);
    }

    /// <summary>Writes a minimal web application serving a single page.</summary>
    private static async Task WriteWebAppAsync(
        string directory, string name, CancellationToken ct)
    {
        var code = $$"""
              Imports Microsoft.AspNetCore.Builder
              Imports Microsoft.AspNetCore.Http

              Namespace {{name}}

                  Module Program

                      Sub Main(args As String())
                          Dim builder = WebApplication.CreateBuilder(args)
                          Dim app = builder.Build()

                          app.MapGet("/", Function()
                                              Return Results.Content(
                                                  "<!DOCTYPE html><html><body><h1>{{name}}</h1></body></html>",
                                                  "text/html")
                                          End Function)

                          app.Run()
                      End Sub

                  End Module

              End Namespace

              """;

        await File.WriteAllTextAsync(
            Path.Combine(directory, "Program.vb"), code, ct)
            .ConfigureAwait(false);

        await WriteWebSupportFilesAsync(directory, name, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a Razor Pages web application.
    /// </summary>
    /// <remarks>
    /// The page is a .vbhtml under Pages, marked @Page, with its PageModel
    /// beside it. Razor Pages finds the page through AddVbViews, the one call
    /// that makes .vbhtml views visible to ASP.NET Core, and maps it with
    /// MapRazorPages, exactly as it maps a .cshtml page.
    ///
    /// The view is never instantiated here: a generated view is a class whose
    /// Model is ReadOnly and which has no Render method, so driving it by hand
    /// is not the integration, and the project did not build (BC30526,
    /// BC30456) when it tried.
    /// </remarks>
    private static async Task WriteRazorPagesAsync(
        string directory, string name, CancellationToken ct)
    {
        var pages = Path.Combine(directory, "Pages");
        Directory.CreateDirectory(pages);

        await File.WriteAllTextAsync(Path.Combine(pages, "Index.vbhtml"), $$"""
            @Page
            @ModelType {{name}}.IndexModel
            <!DOCTYPE html>
            <html>
            <head>
                <title>@Model.Title</title>
            </head>
            <body>
                <h1>@Model.Title</h1>
                <p>Pages are .vbhtml templates compiled by the Visual Basic Razor generator.</p>
                <ul>
                @For Each item In Model.Items
                    <li>@item</li>
                @Next
                </ul>
            </body>
            </html>

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(pages, "IndexModel.vb"), $$"""
            Imports Microsoft.AspNetCore.Mvc.RazorPages

            Namespace {{name}}

                Public Class IndexModel
                    Inherits PageModel

                    Public Property Title As String = "{{name}}"
                    Public Property Items As String() = {"first", "second", "third"}

                    Public Sub OnGet()
                    End Sub

                End Class

            End Namespace

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(directory, "Program.vb"), $$"""
            Imports Microsoft.AspNetCore.Builder
            Imports Microsoft.Extensions.DependencyInjection
            Imports Basalt.Razor.Vb.AspNetCore

            Namespace {{name}}

                Module Program

                    Sub Main(args As String())
                        Dim builder = WebApplication.CreateBuilder(args)

                        builder.Services.AddRazorPages()
                        ' The single call that makes .vbhtml pages visible to ASP.NET Core.
                        builder.Services.AddVbViews()

                        Dim app = builder.Build()

                        app.UseStaticFiles()
                        app.MapRazorPages()

                        app.Run()
                    End Sub

                End Module

            End Namespace

            """, ct).ConfigureAwait(false);

        await WriteWebSupportFilesAsync(directory, name, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a web application with controllers and views.
    /// </summary>
    /// <remarks>
    /// The controller returns its view by name, as any MVC controller does:
    /// AddVbViews lets MVC find Views/Home/Index.vbhtml beside a .cshtml one,
    /// so the controller does not construct the view or call Render on it.
    /// </remarks>
    private static async Task WriteMvcAsync(
        string directory, string name, CancellationToken ct)
    {
        var controllers = Path.Combine(directory, "Controllers");
        Directory.CreateDirectory(controllers);

        var views = Path.Combine(directory, "Views", "Home");
        Directory.CreateDirectory(views);

        await File.WriteAllTextAsync(Path.Combine(views, "Index.vbhtml"), $$"""
            @ModelType {{name}}.HomeViewModel
            <!DOCTYPE html>
            <html>
            <head>
                <title>@Model.Title</title>
            </head>
            <body>
                <h1>@Model.Title</h1>
                <p>Rendered by a controller from a .vbhtml view.</p>
                <ul>
                @For Each item In Model.Items
                    <li>@item</li>
                @Next
                </ul>
            </body>
            </html>

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(controllers, "HomeController.vb"), $$"""
            Imports Microsoft.AspNetCore.Mvc

            Namespace {{name}}

                Public Class HomeViewModel
                    Public Property Title As String = "{{name}}"
                    Public Property Items As String() = {"first", "second", "third"}
                End Class

                Public Class HomeController
                    Inherits Controller

                    Public Function Index() As IActionResult
                        Return View(New HomeViewModel())
                    End Function

                End Class

            End Namespace

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(directory, "Program.vb"), $$"""
            Imports Microsoft.AspNetCore.Builder
            Imports Microsoft.Extensions.DependencyInjection
            Imports Basalt.Razor.Vb.AspNetCore

            Namespace {{name}}

                Module Program

                    Sub Main(args As String())
                        Dim builder = WebApplication.CreateBuilder(args)

                        builder.Services.AddControllersWithViews()
                        ' The single call that makes .vbhtml views visible to MVC.
                        builder.Services.AddVbViews()

                        Dim app = builder.Build()
                        app.UseStaticFiles()
                        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}")

                        app.Run()
                    End Sub

                End Module

            End Namespace

            """, ct).ConfigureAwait(false);

        await WriteWebSupportFilesAsync(directory, name, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the files every web project needs: configuration, launch
    /// settings, and a place for static content.
    /// </summary>
    private static async Task WriteWebSupportFilesAsync(
        string directory, string name, CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(directory, "appsettings.json"), """
            {
              "Logging": {
                "LogLevel": {
                  "Default": "Information",
                  "Microsoft.AspNetCore": "Warning"
                }
              },
              "AllowedHosts": "*"
            }

            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(directory, "appsettings.Development.json"), """
            {
              "Logging": {
                "LogLevel": {
                  "Default": "Debug",
                  "Microsoft.AspNetCore": "Information"
                }
              }
            }

            """, ct).ConfigureAwait(false);

        // Visual Basic's AppDesignerFolder is "My Project", and dotnet run reads
        // launchSettings.json from there; Properties/ is ignored for these projects.
        var properties = Path.Combine(directory, "My Project");
        Directory.CreateDirectory(properties);

        await File.WriteAllTextAsync(Path.Combine(properties, "launchSettings.json"), $$"""
            {
              "profiles": {
                "{{name}}": {
                  "commandName": "Project",
                  "dotnetRunMessages": true,
                  "launchBrowser": true,
                  "applicationUrl": "http://localhost:5000",
                  "environmentVariables": {
                    "ASPNETCORE_ENVIRONMENT": "Development"
                  }
                }
              }
            }

            """, ct).ConfigureAwait(false);

        var web = Path.Combine(directory, "wwwroot");
        Directory.CreateDirectory(web);

        await File.WriteAllTextAsync(Path.Combine(web, "site.css"), """
            body {
                font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
                margin: 2rem auto;
                max-width: 48rem;
                line-height: 1.5;
            }

            """, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Wires up the .vbhtml source generator for projects with views.
    ///
    /// ASP.NET Core's own Razor generator emits C# only, so a Visual Basic
    /// project needs this one to compile its templates. The paths are relative
    /// to the generated project, which sits two levels below the repository
    /// that provides the generator.
    /// </summary>
    private static string VbHtmlSupport(
        ProjectTemplate template, string projectDirectory, BundledRazorPackages? packages, string? sourceRoot)
    {
        if (!template.UsesViews()) return "";
        if (packages is not null)
            return packages.CopyToProject(projectDirectory, includeAspNetCore: template != ProjectTemplate.Blazor);

        // Project references rather than a package: the generator is not
        // published to NuGet, so the generated project points at wherever this
        // IDE was installed. RazorVbPath is written into the project so the
        // paths stay in one place and are easy to retarget.
        //
        // AddVbViews lives in the AspNetCore package, which MVC and Razor Pages
        // need to find the compiled views. Blazor has no such call: its
        // components are mapped by MapRazorComponents.
        var aspNetCore = template is ProjectTemplate.Blazor
            ? ""
            : """<ProjectReference Include="$(RazorVbPath)/Basalt.Razor.Vb.AspNetCore/Basalt.Razor.Vb.AspNetCore.csproj" />""";

        return $"""

          <!--
            Razor emits C# only, so Visual Basic views are compiled by the
            .vbhtml source generator instead. Point RazorVbPath at the folder
            holding Basalt.Razor.Vb if this project is moved.
          -->
          <PropertyGroup>
            <RazorVbPath>{System.Security.SecurityElement.Escape(sourceRoot)}</RazorVbPath>
            <!--
              What the package's props would set: the project folder, from which
              views are registered by path and components namespaced by folder.
            -->
            <BasaltProjectDir>$(MSBuildProjectDirectory)</BasaltProjectDir>
          </PropertyGroup>

          <ItemGroup>
            <CompilerVisibleProperty Include="BasaltProjectDir" />
            <ProjectReference Include="$(RazorVbPath)/Basalt.Razor.Vb/Basalt.Razor.Vb.csproj" />
            {aspNetCore}
            <ProjectReference Include="$(RazorVbPath)/Basalt.Razor.Vb.Generator/Basalt.Razor.Vb.Generator.csproj"
                              OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
            <AdditionalFiles Include="Views/**/*.vbhtml" />
            <AdditionalFiles Include="Pages/**/*.vbhtml" />

            <!--
              Declared here rather than coming from the package's props: those
              are imported for a PackageReference and not for a project one,
              so a .vbrazor reached the compiler as nothing at all and the
              component was never generated.
            -->
            <AdditionalFiles Include="Components/**/*.vbrazor" />

            <!--
              The package's own .props compute this from %(Identity); this
              project declares its own AdditionalFiles instead of importing
              that .props, so it is repeated here. Without it the IDE, which
              builds through a symlinked checkout, resolves a template's
              AdditionalFiles path through the physical filesystem while
              BasaltProjectDir keeps the symlinked path as given: the two
              never match, every view is reported outside the project
              (VBH103), and every component gets the wrong namespace.
            -->
            <AdditionalFiles Update="Views/**/*.vbhtml;Pages/**/*.vbhtml;Components/**/*.vbrazor">
              <BasaltRelativePath Condition="'%(BasaltRelativePath)' == '' and !$([System.IO.Path]::IsPathRooted('%(Identity)'))">%(Identity)</BasaltRelativePath>
              <BasaltRelativePath Condition="'%(BasaltRelativePath)' == '' and $([System.IO.Path]::IsPathRooted('%(Identity)'))">$([MSBuild]::MakeRelative($(MSBuildProjectDirectory), %(FullPath)))</BasaltRelativePath>
            </AdditionalFiles>
            <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="BasaltRelativePath" />
          </ItemGroup>
        """;
    }

    /// <summary>
    /// Folder holding the .vbhtml generator projects.
    ///
    /// Found by walking up from the running IDE to the repository root, so a
    /// generated project references the same copy of the generator the IDE
    /// itself was built from.
    /// </summary>
    private static string? RazorVbRoot(ProjectTemplate template)
    {
        // An explicit setting wins: it lets the IDE point generated projects at
        // wherever it was installed, and lets tests point at the repository.
        var configured = Environment.GetEnvironmentVariable("BASALT_RAZORVB_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return HasRazorProjects(configured, template) ? Path.GetFullPath(configured) : null;
        }

        var directory = AppContext.BaseDirectory;

        while (directory is not null)
        {
            var candidate = Path.Combine(directory, "src");
            if (HasRazorProjects(candidate, template)) return candidate;

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static bool HasRazorProjects(string directory, ProjectTemplate template) =>
        File.Exists(Path.Combine(directory, "Basalt.Razor.Vb", "Basalt.Razor.Vb.csproj"))
        && File.Exists(Path.Combine(directory, "Basalt.Razor.Vb.Generator", "Basalt.Razor.Vb.Generator.csproj"))
        && (template is ProjectTemplate.Blazor or ProjectTemplate.BlazorNet11
            || File.Exists(Path.Combine(directory, "Basalt.Razor.Vb.AspNetCore", "Basalt.Razor.Vb.AspNetCore.csproj")));

    private static async Task<string> WriteAvaloniaAppAsync(
        string directory, string name, CancellationToken ct)
    {
        // Main window, designable in the designer right from the start.
        var windowXaml = Path.Combine(directory, "MainWindow.axaml");
        await File.WriteAllTextAsync(windowXaml, $"""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="{name}.MainWindow"
                    Width="800" Height="500"
                    Title="{name}">
              <Grid>
              </Grid>
            </Window>
            """, ct).ConfigureAwait(false);

        var windowDocument = Model.XamlDocument.Parse(
            await File.ReadAllTextAsync(windowXaml, ct).ConfigureAwait(false), windowXaml);

        await File.WriteAllTextAsync(
            $"{windowXaml}.vb",
            CodeBehindGenerator.Generate(windowDocument, SourceLanguage.VisualBasic),
            ct).ConfigureAwait(false);

        // Application and entry point.
        await File.WriteAllTextAsync(Path.Combine(directory, "App.axaml"), $"""
            <Application xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         x:Class="{name}.App">
              <Application.Styles>
                <FluentTheme />
              </Application.Styles>
            </Application>
            """, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(directory, "App.axaml.vb"), VbApp(name), ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(directory, "Program.vb"), VbProgram(name), ct).ConfigureAwait(false);

        return windowXaml;
    }

    private static string VbApp(string name) => $"""
        Imports Avalonia
        Imports Avalonia.Controls.ApplicationLifetimes
        Imports Avalonia.Markup.Xaml

        Namespace {name}

            Partial Public Class App
                Inherits Application

                Public Overrides Sub Initialize()
                    AvaloniaXamlLoader.Load(Me)
                End Sub

                Public Overrides Sub OnFrameworkInitializationCompleted()
                    Dim desktop = TryCast(ApplicationLifetime, IClassicDesktopStyleApplicationLifetime)
                    If desktop IsNot Nothing Then
                        desktop.MainWindow = New MainWindow()
                    End If

                    MyBase.OnFrameworkInitializationCompleted()
                End Sub

            End Class

        End Namespace

        """;

    private static string VbProgram(string name) => $"""
        Imports Avalonia

        Namespace {name}

            Module Program

                <STAThread>
                Sub Main(args As String())
                    AppBuilder.Configure(Of App)() _
                        .UsePlatformDetect() _
                        .StartWithClassicDesktopLifetime(args)
                End Sub

            End Module

        End Namespace

        """;

    private static async Task WriteConsoleAppAsync(
        string directory, string name, CancellationToken ct)
    {
        var code = $"""
              Namespace {name}

                  Module Program

                      Sub Main(args As String())
                          Console.WriteLine("Ciao dal progetto {name}")
                      End Sub

                  End Module

              End Namespace

              """;

        await File.WriteAllTextAsync(
            Path.Combine(directory, "Program.vb"), code, ct).ConfigureAwait(false);
    }

    private static async Task WriteClassLibraryAsync(
        string directory, string name, CancellationToken ct)
    {
        var code = $"""
              Namespace {name}

                  Public Class Classe1

                  End Class

              End Namespace

              """;

        await File.WriteAllTextAsync(
            Path.Combine(directory, "Classe1.vb"), code, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// .sln file in the classic format. The project type GUID is a constant
    /// defined by Visual Studio, identifying the project as VB.NET.
    /// </summary>
    private static string SolutionFile(string name, string relativeProjectPath)
    {
        const string typeGuid = "F184B08F-C81C-45F6-A57F-5ABD9991F28F";

        // The project GUID is derived from the name: stable across runs, so
        // regenerating the solution does not produce spurious diffs.
        var projectGuid = DeterministicGuid(name).ToString("B").ToUpperInvariant();

        // The .sln format always uses backslashes in paths.
        var windowsPath = relativeProjectPath.Replace(Path.DirectorySeparatorChar, '\\');

        return $$"""
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{{{typeGuid}}}") = "{{name}}", "{{windowsPath}}", "{{projectGuid}}"
            EndProject
            Global
            	GlobalSection(SolutionConfigurationPlatforms) = preSolution
            		Debug|Any CPU = Debug|Any CPU
            		Release|Any CPU = Release|Any CPU
            	EndGlobalSection
            	GlobalSection(ProjectConfigurationPlatforms) = postSolution
            		{{projectGuid}}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
            		{{projectGuid}}.Debug|Any CPU.Build.0 = Debug|Any CPU
            		{{projectGuid}}.Release|Any CPU.ActiveCfg = Release|Any CPU
            		{{projectGuid}}.Release|Any CPU.Build.0 = Release|Any CPU
            	EndGlobalSection
            EndGlobal

            """;
    }

    private static Guid DeterministicGuid(string value)
    {
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return new Guid(hash);
    }
}
