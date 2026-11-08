# Basalt.Razor.Vb

The Visual Basic template compiler for `.vbhtml` MVC views and Razor Pages,
`.vbrazor` Blazor components, and `.vbpage` pages. It includes the source
generator, runtime support and MSBuild integration. Basalt IDE is not required.

## Choose a package

| Application | Package to reference |
| --- | --- |
| ASP.NET Core MVC or Razor Pages | `Basalt.Razor.Vb.AspNetCore` (includes this compiler) |
| Blazor components | `Basalt.Razor.Vb` |
| Classic ASP-style pages with development-time recompilation | `Basalt.Razor.Vb.Hosting` |

For a new web application, install `Basalt.Templates` and create a VB project:

```sh
dotnet new install Basalt.Templates::1.0.0
dotnet new mvc -lang VB -o MySite
```

## Add the compiler directly

```xml
<ItemGroup>
  <PackageReference Include="Basalt.Razor.Vb" Version="1.0.0" />
</ItemGroup>
```

The package collects template files as compiler inputs; there is no separate
code-generation command. For ASP.NET Core views, also use the MVC integration
package and register `builder.Services.AddVbViews()`.

```vbhtml
@ModelType String
<h1>Hello @Model</h1>
@If Model.Length > 0 Then
    <p>A Visual Basic view compiled with the application.</p>
End If
```

Under ASP.NET Core, views inherit `RazorPage(Of TModel)` and carry
`RazorCompiledItem` metadata. Blazor components derive from `ComponentBase`.
The generated classes live in the consuming assembly; ASP.NET Core and Blazor
use their normal runtime discovery. `.vbpage` compilation from disk in
Development is provided separately by `Basalt.Razor.Vb.Hosting`.

## Diagnostics and requirements

Use the .NET 10 SDK. The generator itself targets `netstandard2.0` so that it
can load in the compiler host; that is not a promise that every template
runtime supports `netstandard2.0` applications. Diagnostics and source mappings
point back to the template file, rather than requiring edits to generated VB.

A reference with no template inputs produces a warning. To suppress that
warning deliberately:

```xml
<PropertyGroup>
  <BasaltRazorVbWarnOnEmpty>false</BasaltRazorVbWarnOnEmpty>
</PropertyGroup>
```

## License and support

MIT; the complete license is included as `LICENSE`. Dependencies retain their
own licenses. Source and issues: https://github.com/montagnamarco/basalt.
