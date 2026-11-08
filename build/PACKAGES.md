# Package targets

Run from the repository root with the .NET 10 SDK. These commands build local
artifacts; none publishes, pushes, installs templates or changes a NuGet feed.

```sh
# Four Razor/web packages.
dotnet msbuild build/Packages.proj -t:Razor

# Drawing and the cross-platform WinForms runtime.
dotnet msbuild build/Packages.proj -t:WinForms

# All six NuGet packages.
dotnet msbuild build/Packages.proj -t:NuGet

# Portable IDE with the integrated WinForms Designer and its local packages.
dotnet msbuild build/Packages.proj -t:Designer -p:RuntimeIdentifier=osx-arm64

# NuGet packages plus the IDE/designer archive for one explicit platform.
dotnet msbuild build/Packages.proj -t:All -p:RuntimeIdentifier=osx-arm64

# Refresh checksums for every archive currently in the output directory.
dotnet msbuild build/Packages.proj -t:Checksums
```

With no target specified, the project creates all six NuGets and their
`SHA256SUMS` manifest. `All` also includes the IDE archive in the manifest.
Individual packaging targets invalidate any previous manifest; run `Checksums`
afterward to generate a fresh one.

The commands are the same in PowerShell, bash and other command shells.
`Designer` and `All` require one RID: `win-x64`, `win-arm64`, `osx-x64`,
`osx-arm64`, `linux-x64` or `linux-arm64`. Build each desired RID separately.
Cross-publishing is not runtime testing: smoke-test the result on its actual
operating system before distribution.

Outputs go to `artifacts/packages/`. Override the absolute output directory
with `-p:PackageRoot=/path/to/output`. `Configuration` defaults to `Release`.
The designer target replaces only its own `designer/<rid>/` staging folder
and ZIP archive. NuGet packing overwrites a package at the same version.

## Deliverables

| Artifact | Contents |
| --- | --- |
| `Basalt.Razor.Vb` | Template compiler, generator, runtime and MSBuild assets |
| `Basalt.Razor.Vb.AspNetCore` | MVC and Razor Pages integration |
| `Basalt.Razor.Vb.Hosting` | Development-time `.vbpage` compilation |
| `Basalt.Templates` | VB web project templates |
| `Basalt.Drawing` | SkiaSharp-based `System.Drawing.Common` implementation |
| `Basalt.WinForms` | WinForms runtime assemblies and their dependencies |
| `Basalt.IDE.Designer.<version>.<rid>.zip` | Full IDE, integrated designers, runtime and the two local WinForms packages |

Every `.nupkg` includes its own `README.md` and the repository's MIT
`LICENSE`, and declares its readme and SPDX license expression in the NuGet
metadata. Symbol packages are emitted where supported by the existing
projects. Razor uses the shared `VersionPrefix`; Drawing and WinForms use
`WinFormsVersion`, both in `Directory.Build.props`.

The designer is distributed as part of the IDE, not as an independently
embeddable NuGet SDK. The IDE archive contains `README.md`, `LICENSE` and
`WinFormsPackages/`. It is self-contained, untrimmed and not single-file,
because Roslyn, the designers and Avalonia need their reflection and content
assets. It does not include the .NET SDK, netcoredbg, a signed installer or
Apple notarization. See the README inside it for prerequisites and startup.

For a macOS `.app` with an ad-hoc local signature, the existing
`build/bundle-macos.sh` remains available; its published application also
carries the distribution README and license.

## Verification

```sh
dotnet test tests/Basalt.Tests --filter FullyQualifiedName~PackageDocumentationTests
```

That test creates the actual six packages in a temporary folder and inspects
their README, exact license content, metadata and independence from IDE
packages. No templates are installed. Existing `build/pack.sh --skip-test`
and `build/pack.ps1 -SkipTest` remain available for their original workflow.
The full verification mode of those older scripts installs templates; use
it only when that is intended.
