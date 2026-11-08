# Basalt.Razor.Vb.AspNetCore

ASP.NET Core MVC and Razor Pages integration for Visual Basic `.vbhtml`
templates. This package includes the `Basalt.Razor.Vb` compiler dependency;
the Basalt IDE is not required.

## Start from a template

```sh
dotnet new install Basalt.Templates::1.0.0
dotnet new mvc -lang VB -o MySite
cd MySite
dotnet run
```

For Razor Pages, use `dotnet new webapp -lang VB` instead.

## Add to an existing VB web project

Use the .NET 10 SDK and `Microsoft.NET.Sdk.Web`:

```xml
<ItemGroup>
  <PackageReference Include="Basalt.Razor.Vb.AspNetCore" Version="1.0.0" />
</ItemGroup>
```

Register the integration alongside the framework's MVC services:

```vb
Imports Basalt.Razor.Vb.AspNetCore
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.Extensions.DependencyInjection

Module Program
    Sub Main(args As String())
        Dim builder = WebApplication.CreateBuilder(args)
        builder.Services.AddControllersWithViews()
        builder.Services.AddVbViews()

        Dim app = builder.Build()
        app.MapDefaultControllerRoute()
        app.Run()
    End Sub
End Module
```

An MVC controller returning `View()` can use `Views/Home/Index.vbhtml`:

```vbhtml
<h1>Visual Basic on ASP.NET Core</h1>
<p>The current year is @DateTime.UtcNow.Year.</p>
```

For Razor Pages, register `AddRazorPages()` and map `MapRazorPages()` alongside
`AddVbViews()`. Templates are compiled into the application assembly at build
time. MVC views use `RazorPage(Of TModel)` and framework discovery metadata;
there is no replacement ASP.NET Core runtime.

## Templates and tag helpers

Use `_ViewImports.vbhtml`, `_ViewStart.vbhtml`, layouts, sections and partials
as in an MVC application. Opt into ASP.NET Core tag helpers with:

```vbhtml
@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers
```

Tag-helper availability follows the imported assemblies. Blazor `.vbrazor`
components are compiled by `Basalt.Razor.Vb`; create a Blazor template for its
host and render-mode configuration rather than treating an MVC view as a
component. Classic ASP-style `.vbpage` hosting is a separate package.

## License and support

MIT; the complete license is included as `LICENSE`. Dependencies retain their
own licenses. Source and issues: https://github.com/montagnamarco/basalt.
