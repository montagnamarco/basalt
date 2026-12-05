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

The distribution profile adds `net11.0` assets alongside `net10.0` for
WinForms, Drawing and the Razor web runtimes. From a working directory that
selects SDK 11 with `global.json`, run
`dotnet msbuild /path/to/basalt/build/Packages.proj -t:NuGet -p:BasaltPackNet11=true -p:PackageRoot=/path/to/output`.
The Razor generator and parser retain their `netstandard2.0` host contract.
Pass the same property to `Designer` or `All` to place the dual-target
WinForms and Drawing packages in the desktop archive's `WinFormsPackages`
directory.

To package the experimental .NET 11 desktop runtime, pass both
`-p:BasaltShellTargetFramework=net11.0` and `-p:BasaltPackNet11=true` to
`Designer` or `All` with SDK 11 and the desired RID. This profile writes to
`artifacts/packages-net11/` by default and appends `.net11.0` to the desktop
ZIP name and staging directory. Use distinct package roots if you override
the default so each profile keeps its own copies of the NuGet archives.

The commands are the same in PowerShell, bash and other command shells.
`Designer` and `All` require one RID: `win-x64`, `win-arm64`, `osx-x64`,
`osx-arm64`, `linux-x64` or `linux-arm64`. Build each desired RID separately.
Cross-publishing is not runtime testing: smoke-test the result on its actual
operating system before distribution.

Standard outputs go to `artifacts/packages/`. Override the absolute output directory
with `-p:PackageRoot=/path/to/output`. `Configuration` defaults to `Release`.
The designer target replaces its own staging folder and ZIP archive.
NuGet packing overwrites a package at the same version, while restore keeps
using an existing global cache entry for that package ID and version. Give
each WinForms and Drawing distribution with different contents a distinct
shared `WinFormsVersion`. For local comparisons that intentionally rebuild
the same version, use a separate `NUGET_PACKAGES` directory for each build
and keep that directory selected for the corresponding IDE session.
`Packages.proj` accepts `-p:WinFormsVersion=0.1.1-local.1` for a local
distribution. For a macOS .NET 11 bundle, pass the same version as the
fourth argument, for example
`build/bundle-macos.sh /path/to/output osx-arm64 net11.0 0.1.1-local.1`.
The package IDs, chosen version and package source must agree when the
bundle restores a portable project.
When invoking `Packages.proj` directly from a checkout reached through a
symbolic link, use the physical checkout path (`pwd -P` on macOS and Linux).
NuGet can omit project dependencies from the package metadata if the entry
project and its references are resolved through different paths.
WinForms packing checks that the generated manifest declares Drawing for
each enabled target framework.

## Deliverables

| Artifact | Contents |
| --- | --- |
| `Basalt.Razor.Vb` | Template compiler, generator, runtime and MSBuild assets |
| `Basalt.Razor.Vb.AspNetCore` | MVC and Razor Pages integration |
| `Basalt.Razor.Vb.Hosting` | Development-time `.vbpage` compilation |
| `Basalt.Templates` | VB web project templates |
| `Basalt.Drawing` | SkiaSharp-based `System.Drawing.Common` implementation |
| `Basalt.WinForms` | WinForms runtime assemblies and their dependencies |
| `Basalt.IDE.Designer.<version>.<rid>.zip` | Full IDE, integrated designers, runtime and local WinForms, Drawing and Razor VB packages |

Every `.nupkg` includes its own `README.md` and the repository's MIT
`LICENSE`, and declares its readme and SPDX license expression in the NuGet
metadata. Symbol packages are emitted where supported by the existing
projects. Razor uses the shared `VersionPrefix`; Drawing and WinForms use
`WinFormsVersion`, both in `Directory.Build.props`.

For symbol testing from a checkout with local edits, pack with
`-p:EmbedAllSources=true -p:UseArtifactsOutput=true` and set
`-p:ArtifactsPath` to a new directory. The portable PDBs then contain the
source used by the compiler and retain Source Link metadata. A Source Link
URL for the Git revision can return older text for a locally modified file.

The designer is distributed as part of the IDE, not as an independently
embeddable NuGet SDK. The IDE archive contains `README.md`, `LICENSE` and
`WinFormsPackages/` and `RazorPackages/`. It is self-contained, untrimmed and not single-file,
because Roslyn, the designers and Avalonia need their reflection and content
assets. It does not include the .NET SDK, netcoredbg, a signed installer or
Apple notarization. See the README inside it for prerequisites and startup.

For a macOS `.app` with an ad-hoc local signature, run `build/bundle-macos.sh`.
Both the default .NET 10 bundle and the .NET 11 bundle carry the distribution
README, license, WinForms and Drawing packages, and the Razor VB packages
needed by the IDE's project templates.

From a directory selecting SDK 11, run
`sh /path/to/basalt/build/bundle-macos.sh /path/to/output osx-arm64 net11.0`
to produce `Basalt-net11.app`. It declares macOS 15 as the minimum.
From the same SDK 11 environment, set `BASALT_BUNDLE_NET11_ASSETS=true`
when building `Basalt.app` to keep the IDE on .NET 10 and include both
.NET 10 and .NET 11 package assets. Use a separate output directory for
this configuration.
[Supported operating systems for .NET 11](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md)

## Verification

`bash build/verify-net11-packages.sh /path/to/dual-target/feed` exercises
packaged VB consumers on both .NET 10 and .NET 11, including publishing and
local HTTP requests. The published MVC and Razor Pages forms check model
binding, validation, antiforgery, and rendering through a layout and partial.
A typed VB client also checks the HTTP and JSON contract of the published Web API.
The verifier builds the packaged templates for both targets in an
isolated template hive. The verifier uses SDK 11 and requires both .NET and
ASP.NET Core runtimes. Set `BASALT_VERIFY_NATIVE_ASSETS=1` to check the assembly
targets and versions selected by each consumer. Set
`BASALT_VERIFY_PLAYWRIGHT` to the Playwright package directory to exercise
all four Blazor modes in a browser on both runtimes. The Server probe imports
a collocated module from a packaged VB Razor class library. The Auto probe also
checks enhanced navigation, client CSS isolation, import of a collocated
`.vbrazor.js` module from both renderers, and static form antiforgery validation.

```sh
dotnet test tests/Basalt.Tests --filter FullyQualifiedName~PackageDocumentationTests
```

That test creates the actual six packages in a temporary folder and inspects
their README, exact license content, metadata and independence from IDE
packages. No templates are installed. The Bash and PowerShell packaging
scripts call the same `NuGet` or `WinForms` targets. Set
`BASALT_PACKAGE_ROOT` to a dedicated output folder for a separate run.
Use `build/pack.sh --skip-test` or `build/pack.ps1 -SkipTest` to pack only.
The full verification mode restores into a temporary NuGet cache and installs
the template package into a temporary template hive for the consumer build.
