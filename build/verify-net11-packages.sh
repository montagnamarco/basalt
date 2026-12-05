#!/usr/bin/env bash
# Verify packaged assets from external .NET 10 and .NET 11 consumers without a display.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
feed="$(cd "${1:-$root/artifacts}" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
work="$(pwd -P)"

cat > global.json <<'SDK'
{"sdk":{"version":"11.0.100","rollForward":"latestFeature"}}
SDK

dotnet --version
dotnet --list-runtimes

# Keep the isolated package cache outside the web project's content globs.
mkdir project
cd project

package_version() {
  local package="$1"
  local matches=("$feed/$package".[0-9]*.nupkg)
  if [[ ${#matches[@]} -ne 1 || ! -f "${matches[0]}" ]]; then
    echo "Expected exactly one $package package in $feed" >&2
    return 1
  fi
  local archive="${matches[0]##*/}"
  archive="${archive#"$package."}"
  echo "${archive%.nupkg}"
}

forms_version="$(package_version Basalt.WinForms)"
razor_version="$(package_version Basalt.Razor.Vb.AspNetCore)"
hosting_version="$(package_version Basalt.Razor.Vb.Hosting)"
cat > Consumer.vbproj <<PROJECT
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>\$(BasaltConsumerFramework)</TargetFramework>
    <RootNamespace>Consumer</RootNamespace>
    <OptionStrict>On</OptionStrict>
  </PropertyGroup>
  <PropertyGroup Condition="'\$(Configuration)' == 'Debug'">
    <DefineConstants>\$(DefineConstants),BasaltDevelopment=True</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Basalt.WinForms" Version="[$forms_version]" />
    <PackageReference Include="Basalt.Razor.Vb.AspNetCore" Version="[$razor_version]" />
    <PackageReference Include="Basalt.Razor.Vb.Hosting" Version="[$hosting_version]" Condition="'\$(Configuration)' == 'Debug'" />
  </ItemGroup>
</Project>
PROJECT

mkdir -p Views/Home Views/Shared Pages
cat > Views/Home/Index.vbhtml <<'VIEW'
<h1>Basalt package probe</h1>
VIEW
cat > Views/_ViewImports.vbhtml <<'VIEW'
@Imports Consumer
@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers
VIEW
cat > Views/_ViewStart.vbhtml <<'VIEW'
@Code
    Layout = "_Layout"
End Code
VIEW
cat > Views/Shared/_Layout.vbhtml <<'VIEW'
<main data-testid="package-layout">@RenderBody()</main>
VIEW
cat > Views/Home/Register.vbhtml <<'VIEW'
@ModelType PackageInput
<form asp-controller="Home" asp-action="Register" method="post">
    <input asp-for="DisplayName" />
    <span asp-validation-for="DisplayName"></span>
    <input asp-for="Quantity" />
    <span asp-validation-for="Quantity"></span>
    <button type="submit">Register</button>
</form>
VIEW
cat > Views/Home/Registered.vbhtml <<'VIEW'
@ModelType PackageInput
@Await Html.PartialAsync("_Receipt", Model)
VIEW
cat > Views/Home/_Receipt.vbhtml <<'VIEW'
@ModelType PackageInput
<p data-testid="receipt">Registered @Model.DisplayName for @Model.Quantity</p>
VIEW
cat > Pages/PackageProbe.vbhtml <<'PAGE'
@Page
@Imports Consumer
@ModelType PackageProbeModel
@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers
@Code
    Layout = "/Views/Shared/_Layout.vbhtml"
End Code
<h1>Razor Page from package</h1>
@If Model.Registered Then
    @Await Html.PartialAsync("/Views/Home/_Receipt.vbhtml", Model.Input)
Else
    <form method="post" asp-page-handler="Register">
        <input asp-for="Input.DisplayName" />
        <span asp-validation-for="Input.DisplayName"></span>
        <input asp-for="Input.Quantity" />
        <span asp-validation-for="Input.Quantity"></span>
        <button type="submit">Register</button>
    </form>
End If
PAGE
cat > Probe.vbrazor <<'COMPONENT'
@Page "/probe"
<h1>Blazor on .NET @Environment.Version.Major</h1>
COMPONENT
printf '%s' '<h1><%= 6 * 7 %></h1>' > Compiled.vbpage
cat > Program.vb <<'PROGRAM'
Imports System.ComponentModel.DataAnnotations
Imports System.Diagnostics
Imports System.Drawing
Imports System.IO
Imports System.Reflection
Imports System.Runtime.Versioning
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Windows.Forms
Imports Basalt.Razor.Vb.AspNetCore
#If BasaltDevelopment Then
Imports Basalt.Razor.Vb.Hosting
Imports Microsoft.CodeAnalysis
#End If
Imports Basalt.Web
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.AspNetCore.Components
Imports Microsoft.AspNetCore.Hosting
Imports Microsoft.AspNetCore.Http
Imports Microsoft.AspNetCore.Http.HttpResults
Imports Microsoft.AspNetCore.Mvc
Imports Microsoft.AspNetCore.Mvc.RazorPages
Imports Microsoft.AspNetCore.Razor.Hosting
Imports Microsoft.Extensions.DependencyInjection

Module Program
    Private ReadOnly ExpectedMajor As Integer = Integer.Parse(Environment.GetEnvironmentVariable("BASALT_VERIFY_CONSUMER_MAJOR"))

    Sub Main(arguments As String())
        If Environment.Version.Major <> ExpectedMajor Then Throw New InvalidOperationException($"Expected .NET {ExpectedMajor}.")
        If arguments.Contains("--http") Then
            VerifyHttpAsync().GetAwaiter().GetResult()
            Return
        End If
        If arguments.Length = 2 AndAlso arguments(0) = "--verify-web-api" Then
            VerifyWebApiAsync(arguments(1)).GetAwaiter().GetResult()
            Return
        End If

        If GetType(Form).Assembly.GetName().Name <> "System.Windows.Forms" Then
            Throw New InvalidOperationException("WinForms assembly was not loaded.")
        End If
        VerifyNativeAssembly(GetType(VbPage).Assembly)
        VerifyWindowsDesktopAssemblies()
        Using image As New Bitmap(2, 2)
            image.SetPixel(0, 0, Color.Red)
            If image.GetPixel(0, 0).ToArgb() <> Color.Red.ToArgb() Then
                Throw New InvalidOperationException("Drawing pixel round-trip failed.")
            End If
        End Using

        Dim consumerAssembly = Assembly.GetExecutingAssembly()
        If Not consumerAssembly.GetCustomAttributes(Of RazorCompiledItemAttribute)().
            Any(Function(item) item.Identifier = "/Views/Home/Index.vbhtml") Then
            Throw New InvalidOperationException("Compiled Razor view was not discovered.")
        End If
        If Not consumerAssembly.GetTypes().Any(Function(candidate) GetType(ComponentBase).IsAssignableFrom(candidate)) Then
            Throw New InvalidOperationException("Compiled Blazor component was not discovered.")
        End If

        Dim compiledPage = consumerAssembly.GetTypes().Single(
            Function(candidate) candidate.GetCustomAttribute(Of VbPageRouteAttribute)() IsNot Nothing)
        AssertRenderedPage(compiledPage, "<h1>42</h1>")

#If BasaltDevelopment Then
        VerifyNativeAssembly(GetType(VbPageCompiler).Assembly)
        VerifyDevelopmentPage()
#End If
    End Sub

    Private Sub VerifyNativeAssembly(runtimeAssembly As Assembly)
        If Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") <> "1" Then Return

        Dim framework = runtimeAssembly.GetCustomAttribute(Of TargetFrameworkAttribute)()?.FrameworkName
        If framework <> $".NETCoreApp,Version=v{ExpectedMajor}.0" Then
            Throw New InvalidOperationException(
                $"Expected a .NET {ExpectedMajor} asset for {runtimeAssembly.GetName().Name}; found '{framework}'.")
        End If
    End Sub

    Private Sub VerifyWindowsDesktopAssemblies()
        If Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") <> "1" Then Return

        For Each name In {"System.Windows.Forms", "System.Windows.Forms.Primitives", "Microsoft.VisualBasic.Forms",
                          "System.Windows.Extensions", "System.Drawing.Common", "Accessibility"}
            Dim assemblyPath = Path.Combine(AppContext.BaseDirectory, name & ".dll")
            ' Accessibility keeps version 4.0.0.0 on both targets, so version alone cannot attest the packaged TFM.
            VerifyNativeAssembly(Assembly.LoadFrom(assemblyPath))
            Dim expectedVersion = If(name = "Accessibility", New Version(4, 0, 0, 0), New Version(ExpectedMajor, 0, 0, 0))
            Dim actualVersion = AssemblyName.GetAssemblyName(assemblyPath).Version
            If actualVersion <> expectedVersion Then
                Throw New InvalidOperationException(name & " has assembly version " & actualVersion.ToString())
            End If
        Next
    End Sub

    Private Async Function VerifyHttpAsync() As Task
        Dim builder = WebApplication.CreateBuilder()
        builder.WebHost.UseUrls("http://127.0.0.1:0")
        builder.Services.AddControllersWithViews()
        builder.Services.AddRazorPages()
        builder.Services.AddRazorComponents()
        builder.Services.AddVbViews()

        Dim app = builder.Build()
        app.MapDefaultControllerRoute()
        app.MapRazorPages()
        app.MapVbPages()
        Dim componentType = Assembly.GetExecutingAssembly().GetTypes().Single(
            Function(candidate) candidate.GetCustomAttributes(Of Microsoft.AspNetCore.Components.RouteAttribute)().
                Any(Function(route) route.Template = "/probe"))
        app.MapGet("/probe", Function() New RazorComponentResult(componentType))
        Try
            Await app.StartAsync()
            Using client As New Net.Http.HttpClient With {
                .BaseAddress = New Uri(app.Urls.Single()),
                .Timeout = TimeSpan.FromSeconds(10)
            }
                Dim view = Await client.GetStringAsync("/Home/Index")
                If Not view.Contains("<h1>Basalt package probe</h1>", StringComparison.Ordinal) Then
                    Throw New InvalidOperationException("Unexpected MVC view response: " & view)
                End If
                Await VerifyFormAsync(client, "/Home/Register", "/Home/Register", "", "MVC")
                Dim razorPage = Await client.GetStringAsync("/PackageProbe")
                If Not razorPage.Contains("<h1>Razor Page from package</h1>", StringComparison.Ordinal) Then
                    Throw New InvalidOperationException("Unexpected Razor Page response: " & razorPage)
                End If
                Await VerifyFormAsync(client, "/PackageProbe", "/PackageProbe?handler=Register", "Input.", "Razor Pages")
                Dim page = Await client.GetStringAsync("/compiled")
                If page <> "<h1>42</h1>" Then
                    Throw New InvalidOperationException("Unexpected .vbpage response: " & page)
                End If
                Dim component = Await client.GetStringAsync("/probe")
                If Not component.Contains($"<h1>Blazor on .NET {ExpectedMajor}</h1>", StringComparison.Ordinal) Then
                    Throw New InvalidOperationException("Unexpected Blazor response: " & component)
                End If
            End Using
        Finally
            app.DisposeAsync().AsTask().GetAwaiter().GetResult()
        End Try
    End Function

    Private Async Function VerifyWebApiAsync(assemblyPath As String) As Task
        Dim runtimeConfig = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json")
        Using runtime = JsonDocument.Parse(File.ReadAllText(runtimeConfig))
            If runtime.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString() <> $"net{ExpectedMajor}.0" Then
                Throw New InvalidOperationException("The published Web API does not target the expected framework.")
            End If
        End Using

        Dim start As New ProcessStartInfo("dotnet") With {
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .WorkingDirectory = Path.GetDirectoryName(assemblyPath)
        }
        For Each argument In {assemblyPath, "--urls", "http://127.0.0.1:0"}
            start.ArgumentList.Add(argument)
        Next
        start.Environment("ASPNETCORE_ENVIRONMENT") = "Production"
        start.Environment("DOTNET_ENVIRONMENT") = "Production"

        Using server = Process.Start(start)
            Try
                Dim address = Await ReadWebApiAddressAsync(server)
                Using client As New Net.Http.HttpClient With {
                    .BaseAddress = address,
                    .Timeout = TimeSpan.FromSeconds(10)
                }
                    Await VerifyForecastAsync(client)
                End Using
            Finally
                If Not server.HasExited Then server.Kill(entireProcessTree:=True)
                server.WaitForExit(5000)
            End Try
        End Using
        Console.WriteLine($"Published Web API on .NET {ExpectedMajor}: typed forecast JSON and HTTP 405 passed.")
    End Function

    Private Async Function ReadWebApiAddressAsync(server As Process) As Task(Of Uri)
        Using timeout As New Threading.CancellationTokenSource(TimeSpan.FromSeconds(20))
            Dim line = Await server.StandardOutput.ReadLineAsync(timeout.Token)
            While line IsNot Nothing
                Dim address = Regex.Match(line, "Now listening on: (http://127\.0\.0\.1:[0-9]+)")
                If address.Success Then Return New Uri(address.Groups(1).Value)
                line = Await server.StandardOutput.ReadLineAsync(timeout.Token)
            End While
            Throw New InvalidOperationException("The published Web API exited before listening.")
        End Using
    End Function

    Private Async Function VerifyForecastAsync(client As Net.Http.HttpClient) As Task
        Const route As String = "/WeatherForecast"
        Using response = Await client.GetAsync(route)
            response.EnsureSuccessStatusCode()
            If response.Content.Headers.ContentType?.MediaType <> "application/json" Then
                Throw New InvalidOperationException("The forecast endpoint did not return JSON.")
            End If

            Dim json = Await response.Content.ReadAsStringAsync()
            Dim options As New JsonSerializerOptions(JsonSerializerDefaults.Web) With {.PropertyNameCaseInsensitive = False}
            Dim forecasts = JsonSerializer.Deserialize(Of ForecastContract())(json, options)
            If forecasts Is Nothing OrElse forecasts.Length <> 5 Then Throw New InvalidOperationException("Expected five forecasts.")

            For index As Integer = 0 To forecasts.Length - 1
                Dim forecast = forecasts(index)
                If forecast Is Nothing OrElse forecast.Date = DateOnly.MinValue OrElse
                    forecast.TemperatureC < -20 OrElse forecast.TemperatureC > 54 OrElse
                    forecast.TemperatureF <> 32 + CInt(forecast.TemperatureC / 0.5556) OrElse
                    String.IsNullOrWhiteSpace(forecast.Summary) Then
                    Throw New InvalidOperationException("Unexpected forecast JSON: " & json)
                End If
                If index > 0 AndAlso forecast.Date <> forecasts(index - 1).Date.AddDays(1) Then
                    Throw New InvalidOperationException("Forecast dates were not consecutive.")
                End If
            Next
        End Using

        Using response = Await client.PostAsync(route, Nothing)
            If response.StatusCode <> Net.HttpStatusCode.MethodNotAllowed Then
                Throw New InvalidOperationException("The forecast GET route accepted an unsupported method.")
            End If
        End Using
    End Function

    Private Class ForecastContract
        Public Property [Date] As DateOnly
        Public Property TemperatureC As Integer
        Public Property TemperatureF As Integer
        Public Property Summary As String
    End Class

    Private Async Function VerifyFormAsync(client As Net.Http.HttpClient, formPath As String,
                                           submitPath As String, fieldPrefix As String, surface As String) As Task
        Dim form = Await client.GetStringAsync(formPath)
        Dim token = Regex.Match(form, "name=""__RequestVerificationToken""[^>]*value=""([^""]*)""").Groups(1).Value
        If token.Length = 0 OrElse Not form.Contains("data-testid=""package-layout""", StringComparison.Ordinal) OrElse
            Not form.Contains($"action=""{submitPath}""", StringComparison.Ordinal) Then
            Throw New InvalidOperationException($"The compiled {surface} form did not render its layout, action and antiforgery token: {form}")
        End If

        Dim nameField = fieldPrefix & "DisplayName"
        Dim quantityField = fieldPrefix & "Quantity"
        Dim fields As New Dictionary(Of String, String) From {{nameField, "Ada & Co"}, {quantityField, "3"}}
        Using content As New Net.Http.FormUrlEncodedContent(fields),
              response As Net.Http.HttpResponseMessage = Await client.PostAsync(submitPath, content)
            If response.StatusCode <> Net.HttpStatusCode.BadRequest Then
                Throw New InvalidOperationException($"The {surface} handler accepted a request without antiforgery.")
            End If
        End Using

        fields("__RequestVerificationToken") = token
        fields(nameField) = ""
        fields(quantityField) = "-1"
        Using content As New Net.Http.FormUrlEncodedContent(fields),
              response As Net.Http.HttpResponseMessage = Await client.PostAsync(submitPath, content)
            response.EnsureSuccessStatusCode()
            Dim invalid = Await response.Content.ReadAsStringAsync()
            If Not invalid.Contains("A display name is required.", StringComparison.Ordinal) OrElse
                Not invalid.Contains("Enter a quantity from 1 to 5.", StringComparison.Ordinal) OrElse
                Not invalid.Contains("value=""-1""", StringComparison.Ordinal) Then
                Throw New InvalidOperationException($"The compiled {surface} form did not preserve invalid input and messages: {invalid}")
            End If
        End Using

        fields(nameField) = "Ada & Co"
        fields(quantityField) = "3"
        Using content As New Net.Http.FormUrlEncodedContent(fields),
              response As Net.Http.HttpResponseMessage = Await client.PostAsync(submitPath, content)
            response.EnsureSuccessStatusCode()
            Dim receipt = Await response.Content.ReadAsStringAsync()
            If Not receipt.Contains("data-testid=""receipt"">Registered Ada &amp; Co for 3</p>", StringComparison.Ordinal) OrElse
                Not receipt.Contains("data-testid=""package-layout""", StringComparison.Ordinal) Then
                Throw New InvalidOperationException("The compiled partial did not render the bound model through the layout: " & receipt)
            End If
        End Using
        Console.WriteLine($"{surface} form on .NET {ExpectedMajor}: antiforgery, model binding, validation, layout and partial passed.")
    End Function

#If BasaltDevelopment Then
    Private Sub VerifyDevelopmentPage()
        Const pageName As String = "Development.vbpage"
        Dim pagePath = Path.GetFullPath(pageName)
        Using compiler As New VbPageCompiler(Directory.GetCurrentDirectory(), watch:=False)
            File.WriteAllText(pagePath, "<h1><%= 20 + 22 %></h1>")
            Dim first = compiler.Load(pageName)
            If Not first.Succeeded Then Throw New InvalidOperationException(first.Error)
            AssertRenderedPage(first.Type, "<h1>42</h1>")

            Dim updatedTime = File.GetLastWriteTimeUtc(pagePath).AddSeconds(2)
            File.WriteAllText(pagePath, "<h1>Updated</h1>")
            File.SetLastWriteTimeUtc(pagePath, updatedTime)
            Dim updated = compiler.Load(pageName)
            If Not updated.Succeeded Then Throw New InvalidOperationException(updated.Error)
            AssertRenderedPage(updated.Type, "<h1>Updated</h1>")

            File.WriteAllText(pagePath, "<h1>Invalid</h1>" & vbLf & "<%= MissingName %>")
            File.SetLastWriteTimeUtc(pagePath, updatedTime.AddSeconds(2))
            Dim invalid = compiler.Load(pageName)
            If invalid.Succeeded OrElse invalid.Error Is Nothing OrElse
                Not invalid.Error.Contains("line 2", StringComparison.Ordinal) Then
                Throw New InvalidOperationException("Expected a .vbpage error at line 2: " & invalid.Error)
            End If

            File.WriteAllText(pagePath, "<h1>Recovered</h1>")
            File.SetLastWriteTimeUtc(pagePath, updatedTime.AddSeconds(4))
            Using requestsReady As New Threading.Barrier(4)
                Dim requests = Enumerable.Range(0, requestsReady.ParticipantCount).Select(
                    Function(requestIndex) Task.Factory.StartNew(
                        Function()
                            If Not requestsReady.SignalAndWait(TimeSpan.FromSeconds(15)) Then
                                Throw New TimeoutException("Concurrent .vbpage requests did not start.")
                            End If
                            Return compiler.Load(pageName)
                        End Function, Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    ).ToArray()
                Dim recovered = Task.WhenAll(requests).GetAwaiter().GetResult()
                If Not recovered.All(Function(result) result.Succeeded AndAlso result.Type Is recovered(0).Type) Then
                    Throw New InvalidOperationException("Concurrent .vbpage requests did not share the recovered compilation.")
                End If
                AssertRenderedPage(recovered(0).Type, "<h1>Recovered</h1>")
            End Using
        End Using
        VerifyCompilerShutdown(pageName)
    End Sub

    Private Sub VerifyCompilerShutdown(pageName As String)
        Using defaults As New VbPageCompiler(Directory.GetCurrentDirectory(), watch:=False),
              started As New Threading.ManualResetEventSlim(),
              resumeCompilation As New Threading.ManualResetEventSlim(),
              compiler As New VbPageCompiler(Directory.GetCurrentDirectory(), watch:=False) With {
                  .References = New PausedPageReferences(defaults.References, started, resumeCompilation)
              }
            Dim loading = Task.Run(Function() compiler.Load(pageName))
            Try
                If Not started.Wait(TimeSpan.FromSeconds(15)) Then
                    Throw New TimeoutException("The page compiler did not reach Roslyn.")
                End If
                compiler.Dispose()
            Finally
                resumeCompilation.Set()
            End Try

            Dim page = loading.GetAwaiter().GetResult()
            If Not page.Succeeded Then Throw New InvalidOperationException(page.Error)
            Dim context = Runtime.Loader.AssemblyLoadContext.GetLoadContext(page.Type.Assembly)
            If context Is Nothing OrElse Runtime.Loader.AssemblyLoadContext.All.Contains(context) Then
                Throw New InvalidOperationException("The stopped compiler retained an in-flight page assembly.")
            End If
            AssertRenderedPage(page.Type, "<h1>Recovered</h1>")
        End Using
    End Sub

    Private NotInheritable Class PausedPageReferences
        Implements IReadOnlyList(Of MetadataReference)

        Private ReadOnly _references As IReadOnlyList(Of MetadataReference)
        Private ReadOnly _started As Threading.ManualResetEventSlim
        Private ReadOnly _resumeCompilation As Threading.ManualResetEventSlim

        Public Sub New(references As IReadOnlyList(Of MetadataReference), started As Threading.ManualResetEventSlim,
                       resumeCompilation As Threading.ManualResetEventSlim)
            _references = references
            _started = started
            _resumeCompilation = resumeCompilation
        End Sub

        Public ReadOnly Property Count As Integer Implements IReadOnlyCollection(Of MetadataReference).Count
            Get
                Return _references.Count
            End Get
        End Property

        Public ReadOnly Property Item(index As Integer) As MetadataReference Implements IReadOnlyList(Of MetadataReference).Item
            Get
                Return _references(index)
            End Get
        End Property

        Public Function GetEnumerator() As IEnumerator(Of MetadataReference) Implements IEnumerable(Of MetadataReference).GetEnumerator
            _started.Set()
            If Not _resumeCompilation.Wait(TimeSpan.FromSeconds(15)) Then
                Throw New TimeoutException("Page compilation was not resumed.")
            End If
            Return _references.GetEnumerator()
        End Function

        Private Function GetUntypedEnumerator() As Collections.IEnumerator Implements Collections.IEnumerable.GetEnumerator
            Return GetEnumerator()
        End Function
    End Class
#End If

    Private Sub AssertRenderedPage(pageType As Type, expectedHtml As String)
        Dim page = DirectCast(Activator.CreateInstance(pageType), VbPage)
        Using output As New StringWriter()
            page.ExecuteAsync(New DefaultHttpContext(), output).GetAwaiter().GetResult()
            If output.ToString() <> expectedHtml Then
                Throw New InvalidOperationException("Unexpected .vbpage output: " & output.ToString())
            End If
        End Using
    End Sub
End Module

Public Class HomeController
    Inherits Controller

    Public Function Index() As IActionResult
        Return View()
    End Function

    <HttpGet>
    Public Function Register() As IActionResult
        Return View(New PackageInput())
    End Function

    <HttpPost, ValidateAntiForgeryToken>
    Public Function Register(input As PackageInput) As IActionResult
        If Not ModelState.IsValid Then Return View(input)
        Return View("Registered", input)
    End Function
End Class

Public Class PackageInput
    <Required(ErrorMessage:="A display name is required.")>
    Public Property DisplayName As String

    <Range(1, 5, ErrorMessage:="Enter a quantity from 1 to 5.")>
    Public Property Quantity As Integer
End Class

Public Class PackageProbeModel
    Inherits PageModel

    <BindProperty>
    Public Property Input As New PackageInput()

    Public Property Registered As Boolean

    Public Function OnPostRegister() As IActionResult
        Registered = ModelState.IsValid
        Return Page()
    End Function
End Class
PROGRAM

second_source="${BASALT_VERIFY_DEPENDENCY_SOURCE:-https://api.nuget.org/v3/index.json}"
restore_consumer() {
  dotnet restore Consumer.vbproj -p:Configuration="$1" "-p:BasaltConsumerFramework=$2" --packages "$work/packages" \
    --source "$feed" --source "$second_source"
}

verify_package_origin() {
  local package="$1"
  local version
  version="$(package_version "$package")"
  local package_id
  package_id="$(printf '%s' "$package" | tr '[:upper:]' '[:lower:]')"
  if ! cmp -s "$feed/$package.$version.nupkg" \
    "$work/packages/$package_id/$version/$package_id.$version.nupkg"; then
    echo "Restored $package $version did not come from the supplied archives." >&2
    return 1
  fi
}

verify_consumer() (
  local runtime_major="$1"
  local framework="net$runtime_major.0"
  local framework_property="-p:BasaltConsumerFramework=$framework"
  local published="$work/published-$framework"
  export BASALT_VERIFY_CONSUMER_MAJOR="$runtime_major"

  restore_consumer Debug "$framework"
  for package in Basalt.Drawing Basalt.WinForms Basalt.Razor.Vb Basalt.Razor.Vb.AspNetCore Basalt.Razor.Vb.Hosting; do
    verify_package_origin "$package"
  done
  dotnet build Consumer.vbproj -c Debug "$framework_property" --no-restore --nologo --disable-build-servers
  mkdir "$work/development-$framework"
  (cd "$work/development-$framework" && dotnet "$work/project/bin/Debug/$framework/Consumer.dll")
  echo "WinForms, Drawing, MVC, Blazor and .vbpage build checks passed on .NET $runtime_major."

  restore_consumer Release "$framework"
  dotnet publish Consumer.vbproj -c Release "$framework_property" --no-restore --nologo --disable-build-servers -o "$published"
  if find "$published" -type f \( -name '*.vbpage' -o -name '*.vbhtml' -o -name '*.vbrazor' \) | grep .; then
    echo "Unexpected template sources in the publish output." >&2
    exit 1
  fi
  for development_assembly in Basalt.Razor.Vb.Hosting.dll Microsoft.CodeAnalysis.VisualBasic.dll; do
    if [[ -e "$published/$development_assembly" ]]; then
      echo "Unexpected development dependency in the publish output: $development_assembly" >&2
      exit 1
    fi
  done
  mkdir "$work/launch-$framework"
  cd "$work/launch-$framework"
  dotnet "$published/Consumer.dll"
  echo "The published .NET $runtime_major consumer ran without the template sources."
  dotnet "$published/Consumer.dll" --http
  echo "MVC, Razor Pages, precompiled .vbpage and static Blazor HTTP responses passed on .NET $runtime_major."
)

verify_consumer 10
verify_consumer 11
cd "$work"

mkdir "$work/portable-forms" "$work/portable-library"
cat > "$work/portable-library/PortableLibrary.vbproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net48;net10.0-windows;net11.0-windows</TargetFrameworks>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
</Project>
PROJECT
cat > "$work/portable-library/FormMetadata.vb" <<'PROGRAM'
Imports System.Windows.Forms

Public Module FormMetadata
    Public Function FormAssemblyName() As String
        Return GetType(Form).Assembly.GetName().Name
    End Function
End Module
PROGRAM
cd "$work/portable-forms"
cat > "$work/portable-project-template" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>PORTABLE_TEST_FRAMEWORK-windows</TargetFramework>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../portable-library/PortableLibrary.vbproj" />
  </ItemGroup>
</Project>
PROJECT
cat > Program.vb <<'PROGRAM'
Imports PortableLibrary

Module Program
    Sub Main(arguments As String())
        If Environment.Version.Major <> Integer.Parse(arguments(0)) OrElse FormAssemblyName() <> "System.Windows.Forms" Then
            Throw New InvalidOperationException("The portable WinForms application failed to load on the expected runtime.")
        End If
    End Sub
End Module
PROGRAM
cp ../portable-library/PortableLibrary.vbproj "$work/original-library.vbproj"
retarget_directory="$root/src/Basalt.Workspace/WindowsDesktop"
retarget_properties=(
  "-p:DirectoryBuildPropsPath=$retarget_directory/Basalt.WindowsDesktop.props"
  "-p:BeforeMicrosoftNETSdkTargets=$retarget_directory/Basalt.WindowsDesktop.Retarget.targets"
  "-p:CustomAfterMicrosoftCommonTargets=$retarget_directory/Basalt.WindowsDesktop.targets"
  "-p:BasaltWinFormsVersion=$forms_version"
)
for runtime_major in 10 11; do
  framework="net$runtime_major.0"
  sed "s/PORTABLE_TEST_FRAMEWORK/$framework/" "$work/portable-project-template" > "$work/original-portable.vbproj"
  cp "$work/original-portable.vbproj" Portable.vbproj
  dotnet restore Portable.vbproj --packages "$work/packages" --source "$feed" --source "$second_source" \
    "${retarget_properties[@]}"
  dotnet build Portable.vbproj --no-restore --nologo --disable-build-servers -m:1 "${retarget_properties[@]}"
  dotnet "bin/basalt/Debug/$framework/Portable.dll" "$runtime_major"
  cmp Portable.vbproj "$work/original-portable.vbproj"
  cmp ../portable-library/PortableLibrary.vbproj "$work/original-library.vbproj"
  echo "The Windows Forms project and its multitarget library ran on portable $framework without rewriting either project."
done

mkdir "$work/late-portable-forms"
cp Program.vb "$work/late-portable-forms/"
cd "$work/late-portable-forms"
cat > "$work/original-directory-build.targets" <<'TARGETS'
<Project>
  <PropertyGroup>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
</Project>
TARGETS
cp "$work/original-directory-build.targets" Directory.Build.targets
cat > "$work/original-directory-packages.props" <<'PROPS'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Basalt.WinForms" Version="9.8.7" />
    <PackageVersion Include="Basalt.Drawing" Version="0.0.1" />
  </ItemGroup>
</Project>
PROPS
cp "$work/original-directory-packages.props" Directory.Packages.props
for runtime_major in 10 11; do
  framework="net$runtime_major.0"
  sed -e "s/PORTABLE_TEST_FRAMEWORK-windows/$framework/" -e '/<UseWindowsForms>/d' \
    "$work/portable-project-template" > "$work/original-late-portable.vbproj"
  cp "$work/original-late-portable.vbproj" Portable.vbproj
  dotnet restore Portable.vbproj --packages "$work/packages" --source "$feed" --source "$second_source" \
    "${retarget_properties[@]}"
  dotnet build Portable.vbproj --no-restore --nologo --disable-build-servers -m:1 "${retarget_properties[@]}"
  dotnet "bin/basalt/Debug/$framework/Portable.dll" "$runtime_major"
  grep -Fq "\"Basalt.WinForms/$forms_version\"" obj/basalt/project.assets.json
  grep -Fq "\"Basalt.Drawing/$forms_version\"" obj/basalt/project.assets.json
  cmp Portable.vbproj "$work/original-late-portable.vbproj"
  cmp Directory.Build.targets "$work/original-directory-build.targets"
  cmp Directory.Packages.props "$work/original-directory-packages.props"
  cmp ../portable-library/PortableLibrary.vbproj "$work/original-library.vbproj"
  echo "The portable $framework project ran with late WinForms activation and central package versions."
done

verify_microsoft_winforms_reference() {
  mkdir "$work/microsoft-reference" "$work/binary-consumer"
  cd "$work/microsoft-reference"
  cat > MicrosoftReference.vbproj <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-windows</TargetFramework>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
</Project>
PROJECT
  cat > AssemblyVersions.vb <<'PROGRAM'
Public Module AssemblyVersions
    Public Function ReadWindowsDesktopVersions() As String
        Return GetType(System.Windows.Forms.Form).Assembly.GetName().Version.ToString() &
            "/" & GetType(System.Drawing.Bitmap).Assembly.GetName().Version.ToString()
    End Function
End Module
PROGRAM
  dotnet restore MicrosoftReference.vbproj --packages "$work/packages" --source "$second_source"
  dotnet build MicrosoftReference.vbproj --no-restore --nologo --disable-build-servers -m:1

  cd "$work/binary-consumer"
  cat > BinaryConsumer.vbproj <<PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Basalt.WinForms" Version="[$forms_version]" />
    <Reference Include="MicrosoftReference" HintPath="../microsoft-reference/bin/Debug/net11.0-windows/MicrosoftReference.dll" />
  </ItemGroup>
</Project>
PROJECT
  cat > Program.vb <<'PROGRAM'
Imports MicrosoftReference

Module Program
    Sub Main()
        Dim versions = ReadWindowsDesktopVersions()
        If versions <> "11.0.0.0/11.0.0.0" Then Throw New InvalidOperationException(versions)
    End Sub
End Module
PROGRAM
  dotnet restore BinaryConsumer.vbproj --packages "$work/packages" --source "$feed" --source "$second_source"
  dotnet build BinaryConsumer.vbproj --no-restore --nologo --disable-build-servers -m:1
  dotnet bin/Debug/net11.0/BinaryConsumer.dll
  echo "The library compiled against Microsoft WinForms ran unchanged with Basalt's .NET 11 runtime."
}

if [[ "${BASALT_VERIFY_NATIVE_ASSETS:-}" == "1" ]]; then
  verify_microsoft_winforms_reference
fi

template_version="$(package_version Basalt.Templates)"
template_hive="$work/template-hive"
dotnet new install "$feed/Basalt.Templates.$template_version.nupkg" --debug:custom-hive "$template_hive"

verify_template() {
  local framework="$1"
  local template="$2"
  local output="$3"
  shift 3
  local project_dir="$work/generated/$framework/$output"
  dotnet new "$template" --language VB --Framework "$framework" --name TemplateProbe \
    --output "$project_dir" --no-update-check --debug:custom-hive "$template_hive" "$@"
  dotnet restore "$project_dir" --packages "$work/packages" --source "$feed" --source "$second_source"
  dotnet build "$project_dir" --no-restore --nologo --disable-build-servers -warnaserror:ASPDEPR011
}

append_prerender_state_probe() {
  cat >> "$1" <<'PROBE'

<p data-testid="prerender-state">@PrerenderToken</p>

@Code
    <Global.Microsoft.AspNetCore.Components.PersistentState>
    Public Property PrerenderToken As String

    Protected Overrides Sub OnInitialized()
        If PrerenderToken Is Nothing Then
            PrerenderToken = If(RendererInfo.IsInteractive, "missing", Guid.NewGuid().ToString("N"))
        End If
    End Sub
End Code
PROBE
}

verify_library_assets() {
  local framework="$1" project_file="$2" counter="$3"
  local library="$work/asset-library-$framework"
  local library_feed="$work/asset-library-feed-$framework"
  local library_version="1.${framework#net}"
  local generator_version
  generator_version="$(package_version Basalt.Razor.Vb)"
  mkdir -p "$library/Components" "$library_feed"

  cat > "$library/AssetLibrary.vbproj" <<PROJECT
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFramework>$framework</TargetFramework>
    <RootNamespace>PackageAssets</RootNamespace>
    <PackageId>Basalt.Verify.AssetLibrary</PackageId>
    <Version>$library_version</Version>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <PackageReference Include="Basalt.Razor.Vb" Version="[$generator_version]" PrivateAssets="all" />
  </ItemGroup>
</Project>
PROJECT
  cat > "$library/Components/LibraryModule.vbrazor" <<'COMPONENT'
@Imports Microsoft.JSInterop
@Inject IJSRuntime LibraryScripts

<button type="button" @onclick="AddressOf LoadModuleAsync">Load library module</button>
<p data-testid="library-module-result">@result</p>

@Code
    Private result As String = ""

    Private Async Function LoadModuleAsync() As Task
        Dim scripts = Await LibraryScripts.InvokeAsync(Of IJSObjectReference)(
            "import", "./_content/Basalt.Verify.AssetLibrary/Components/LibraryModule.vbrazor.js")
        result = Await scripts.InvokeAsync(Of String)("identify")
        Await scripts.DisposeAsync()
    End Function
End Code
COMPONENT
  cat > "$library/Components/LibraryModule.vbrazor.js" <<'MODULE'
export function identify() {
    return 'Module from the installed Razor library';
}
MODULE
  dotnet restore "$library/AssetLibrary.vbproj" --packages "$work/packages" --source "$feed" --source "$second_source"
  dotnet pack "$library/AssetLibrary.vbproj" -c Release --no-restore --nologo --disable-build-servers -m:1 -o "$library_feed"
  dotnet add "$project_file" package Basalt.Verify.AssetLibrary --version "[$library_version]" --no-restore
  dotnet restore "$project_file" --packages "$work/packages" --source "$library_feed" --source "$feed" --source "$second_source"
  printf '\n@Imports PackageAssets.Components\n<LibraryModule />\n' >> "$counter"
}

verify_templates() {
  local framework="$1"
  local runtime_version="${framework#net}"
  local template mode auto_project counter published project_directory project_file

  for template in mvc web webapp webapi vbpages; do
    verify_template "$framework" "$template" "$template"
  done
  published="$work/publish-webapi-$framework"
  dotnet publish "$work/generated/$framework/webapi/TemplateProbe.vbproj" -c Release --no-restore \
    --nologo --disable-build-servers -m:1 -o "$published"
  BASALT_VERIFY_CONSUMER_MAJOR="${runtime_version%%.*}" \
    dotnet "$work/published-$framework/Consumer.dll" --verify-web-api "$published/TemplateProbe.dll"
  for mode in None Server WebAssembly Auto; do
    verify_template "$framework" blazor "blazor-$mode" --interactivity "$mode"
  done
  echo "All six VB templates built for $framework, including all four Blazor modes."

  if [[ -z "${BASALT_VERIFY_PLAYWRIGHT:-}" ]]; then
    return 0
  fi

  for mode in None Server WebAssembly; do
    project_directory="$work/generated/$framework/blazor-$mode"
    project_file="$project_directory/TemplateProbe.vbproj"
    case "$mode" in
      Server)
        counter="$project_directory/Components/Pages/Counter.vbrazor"
        verify_library_assets "$framework" "$project_file" "$counter"
        ;;
      WebAssembly)
        project_file="$project_directory/TemplateProbe/TemplateProbe.vbproj"
        counter="$project_directory/TemplateProbe.Client/Pages/Counter.vbrazor"
        ;;
    esac
    if [[ "$mode" != None ]]; then
      printf '\n<p data-testid="renderer">@RendererInfo.Name</p>\n' >> "$counter"
      append_prerender_state_probe "$counter"
    fi
    published="$work/publish-$mode-$framework"
    dotnet publish "$project_file" -c Release --no-restore --nologo --disable-build-servers -m:1 -o "$published"
    node "$root/build/verify-blazor-auto.cjs" "$BASALT_VERIFY_PLAYWRIGHT" "$published" TemplateProbe "$mode"
  done

  auto_project="$work/generated/$framework/blazor-Auto"
  counter="$auto_project/TemplateProbe.Client/Pages/Counter.vbrazor"
  published="$work/publish-auto-$framework"
  printf '\n<p data-testid="renderer" class="package-css-probe">@RendererInfo.Name</p>\n' >> "$counter"
  append_prerender_state_probe "$counter"
  cat >> "$counter" <<'PROBE'

@Imports PackageProbeEvents
@Imports Microsoft.JSInterop
@Inject IJSRuntime ProbeScripts

<button type="button" @onmousebasaltprobe="AddressOf ReceiveCustomEvent">Custom event</button>
<p data-testid="custom-event-count">@customEventCount</p>
<input aria-label="Native input" @oninput="AddressOf ReceiveNativeInput" />
<p data-testid="native-input-value">@nativeInputValue</p>
<button type="button" @onclick="AddressOf ImportCollocatedModuleAsync">Load collocated module</button>
<p data-testid="collocated-module-result">@collocatedModuleResult</p>

@Code
    Private customEventCount As Integer
    Private nativeInputValue As String = ""
    Private collocatedModuleResult As String = ""

    Private Async Function ImportCollocatedModuleAsync() As Task
        Dim scripts = Await ProbeScripts.InvokeAsync(Of IJSObjectReference)(
            "import", "./Pages/Counter.vbrazor.js")
        collocatedModuleResult = Await scripts.InvokeAsync(Of String)("identify", RendererInfo.Name)
        Await scripts.DisposeAsync()
    End Function

    Private Sub ReceiveCustomEvent(args As ProbeEventArgs)
        customEventCount += args.Amount
    End Sub

    Private Sub ReceiveNativeInput(args As ChangeEventArgs)
        nativeInputValue = CStr(args.Value)
    End Sub
End Code
PROBE
  cat > "$counter.js" <<'MODULE'
export function identify(renderer) {
    return 'Counter module from ' + renderer;
}
MODULE
  cat > "$auto_project/TemplateProbe.Client/ProbeEvents.vb" <<'VB'
Namespace Global.PackageProbeEvents
    <Microsoft.AspNetCore.Components.EventHandler("onmousebasaltprobe", GetType(ProbeEventArgs), True, True)>
    <Microsoft.AspNetCore.Components.EventHandler("oninput", GetType(ProbeEventArgs), True, True)>
    Public Class EventHandlers
    End Class

    Public Class ProbeEventArgs
        Inherits EventArgs
        Public Property Amount As Integer
    End Class
End Namespace
VB
  cat > "$auto_project/TemplateProbe/wwwroot/TemplateProbe.lib.module.js" <<'MODULE'
export function afterWebStarted(blazor) {
    try {
        blazor.registerCustomEventType('click', { browserEventName: 'input' });
        document.documentElement.dataset.basaltNativeClickRegistration = 'accepted';
    } catch (error) {
        document.documentElement.dataset.basaltNativeClickRegistration = error.message;
    }

    blazor.registerCustomEventType('mousebasaltprobe', {
        browserEventName: 'click',
        createEventArgs: () => ({ amount: 7 })
    });
}
MODULE
  printf '.package-css-probe { --basalt-package-probe: isolated; }\n' > "$counter.css"
  printf '\n<p data-testid="outside-css-probe" class="package-css-probe">Home CSS probe</p>\n' \
    >> "$auto_project/TemplateProbe/Components/Pages/Home.vbrazor"
  sed 's/Global\.Basalt\.Sample\.Mvc\.Subscription/Global.TemplateProbe.Subscription/g' \
    "$root/samples/Basalt.Sample.Mvc/Components/Subscribe.vbrazor" \
    > "$auto_project/TemplateProbe/Components/Pages/Subscribe.vbrazor"
  cp "$root/samples/Basalt.Sample.Mvc/Subscription.vb" "$auto_project/TemplateProbe/"
  dotnet publish "$auto_project/TemplateProbe/TemplateProbe.vbproj" -c Release --no-restore \
    --nologo --disable-build-servers -m:1 -o "$published"
  node "$root/build/verify-blazor-auto.cjs" "$BASALT_VERIFY_PLAYWRIGHT" "$published" TemplateProbe
}

verify_templates net10.0
verify_templates net11.0
