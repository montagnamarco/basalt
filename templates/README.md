# Basalt.Templates

Visual Basic web project templates for .NET 10: MVC, Razor Pages, Web API,
empty ASP.NET Core, Blazor Web App and Classic ASP-style `.vbpage` sites.
The templates work with the .NET CLI without installing Basalt IDE.

## Install and create a project

```sh
dotnet new install Basalt.Templates::1.0.0
dotnet new mvc -lang VB -o MySite
cd MySite
dotnet run
```

For a local package, pass its `.nupkg` path to `dotnet new install` instead.

| Template | Command |
| --- | --- |
| MVC with `.vbhtml` views | `dotnet new mvc -lang VB` |
| Razor Pages with `.vbhtml` pages | `dotnet new webapp -lang VB` |
| Web API | `dotnet new webapi -lang VB` |
| Empty web application | `dotnet new web -lang VB` |
| Blazor Web App with `.vbrazor` components | `dotnet new blazor -lang VB` |
| Classic ASP-style `.vbpage` pages | `dotnet new vbpages -lang VB` |

Use `dotnet new <template> -lang VB --help` for template-specific options.
The generated projects reference the appropriate `Basalt.Razor.Vb*` packages.
WinForms projects and the visual designer are provided by the Basalt IDE;
they are not included in this web template package.

## Remove

```sh
dotnet new uninstall Basalt.Templates
```

## License and support

MIT; the complete license is included as `LICENSE`. Dependencies retain their
own licenses. Source and issues: https://github.com/montagnamarco/basalt.
