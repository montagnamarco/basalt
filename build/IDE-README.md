# Basalt IDE and WinForms Designer

Portable Basalt IDE distribution, including the WinForms visual designer,
Avalonia designer, VB.NET editor, Razor support and debugger integration.
The designer is part of the IDE; this archive is not a standalone designer
SDK and does not install a Visual Studio extension.

## Start

Extract the complete archive into one directory; keep its subdirectories.
Choose an archive matching both the operating system and CPU architecture.

- Windows: run `Basalt.Shell.exe`.
- macOS or Linux: run `./Basalt.Shell` from a terminal. If the extractor did
  not preserve permissions, run `chmod +x Basalt.Shell` first.
- macOS: start the IDE and desktop applications from a graphical session
  with an active display.
- Linux: a graphical session and the native system libraries required by
  Avalonia, SkiaSharp and any web-view functionality must be available.

The archive includes the .NET runtime for its target platform. Install the SDK
required by your projects separately, such as .NET 10 for `net10.0` or .NET 11
for `net11.0`. Use a .NET SDK that matches the IDE executable's architecture
for in-process MSBuild. On Windows ARM64, use the `win-arm64` archive with
the ARM64 SDK. The `win-x64` archive running under emulation requires an x64
SDK for project loading.

Install netcoredbg separately
for debugging; set `BASALT_NETCOREDBG` to its executable or place it under
`~/.basalt/debugger/<rid>/`. The adapter is not bundled in this archive.

Set `BASALT_SYMBOL_SERVER` in the IDE's environment to the HTTPS base URL of
a symbol store that serves Portable PDBs. Before starting a debuggee, Basalt
looks up missing symbols for the startup assembly and its managed references
resolved inside the output directory. It checks each PDB against its assembly
before saving it beside the DLL. Existing PDBs stay in place and the debuggee
still starts if the server is unavailable.

This is a portable build, without an installer, platform code signing or
Apple notarization. On macOS, `build/bundle-macos.sh` in the source repository
can create the application bundle with an ad-hoc signature for local use.

## WinForms designer

Open a VB.NET project and its form in Basalt. Keep `Form.vb`,
`Form.Designer.vb` and `Form.resx` together when moving an existing form.
The designer edits generated designer code and resources; review the changes
in source control before adopting a migrated project.

For an SDK-style Windows project, keep its `net*-windows` framework and
`UseWindowsForms` setting when opening it in Basalt on macOS or Linux. The IDE
adapts the build temporarily to the corresponding portable .NET target and
Basalt.Forms, with .NET 10 as the minimum. The Windows project stays intact.
Build output is isolated in `bin/basalt`
and `obj/basalt`. Choose the startup project, build, and run without debugging
before configuring a debugger.

On a fresh checkout, the Problems panel can show BASALT1002 for unresolved
references. Choose **Build > Restore NuGet Packages** to restore the
dependencies and refresh the editor before editing or building.

A non-SDK .NET Framework project needs migration to SDK-style modern .NET
first. Native Win32/COM/ActiveX dependencies and Windows-specific application
code still need porting. Opening the original project with a bare `dotnet run`
outside Basalt does not apply the IDE's temporary build adaptation.

On macOS and Linux, Output identifies projects that declare COM references
directly without a condition. For retargeted builds, BASALT1003 identifies COM
references active in the selected build, including references from imports.
Output also identifies projects that set `UseWPF` directly without a
condition. BASALT1001 reports WPF when it is active in a retargeted build,
including when it is enabled by an import. WPF requires Windows.

The `WinFormsPackages` directory contains the matching `Basalt.WinForms` and
`Basalt.Drawing` NuGet packages for the IDE's local package source. These are
runtime libraries, separately usable without the IDE. They do not make Win32,
COM, ActiveX or native window-handle integrations portable.
New WinForms projects generated from these packages include a relative
`BasaltWinFormsPackages` feed. Keep it with the project when moving the
solution. Restore uses a fingerprinted cache under `obj/basalt-winforms/`
by default.

For .NET 11 projects, use the .NET 11 IDE build to preview custom controls
compiled for that target in either desktop designer.

Keep the bundle's `WindowsDesktop` directory with the IDE. If a file needed
to adapt a Windows Forms build is missing, the Output panel reports its path
when you open the solution and again when you build.

In either desktop designer, Tab and Shift+Tab select controls. Ctrl+Tab and
Ctrl+Shift+Tab leave the design surface. F4 moves focus directly to Properties.

The packages are previews; validate the controls and platform integrations
your application uses. A packaged application is not evidence that all its
features have been tested on every target operating system.

## Avalonia designer

Open an `.axaml` or `.xaml` view in the designer to preview it using the
owning project's resources. A successful build also makes the project's custom
controls available to the preview. Keep the project's resource files and any
linked resource paths when moving a solution.

The open preview refreshes when a declared XAML dictionary is saved or replaced,
including dictionaries linked from outside the project. If an updated build
assembly cannot be loaded, the Output panel reports its path and the designer
keeps the previous preview.

## Razor VB projects

The `RazorPackages` directory supplies the compiler package and ASP.NET Core
integration for Razor Pages, MVC and Blazor templates. New solutions created
from these packages include a relative `BasaltRazorPackages` feed. Keep that
directory beside the generated project when moving the solution so restore
can find its packages on another machine.
Restore uses a project-local cache under `obj/basalt-razor/` by default.
The cache path includes a fingerprint of the bundled packages, so an older
archive with the same package version cannot replace the bundled copy.

For an existing solution that already uses a relative `BasaltRazorPackages`
feed, update the matching archives in that folder from a dual-target bundle.
If the project still restores the `net10.0` runtime asset for a `net11.0`
target, give its restore a fresh project-local cache. For a project with no
explicit `RestorePackagesPath`, add this to its project file:

```xml
<PropertyGroup>
  <RestorePackagesPath Condition="'$(RestorePackagesPath)' == ''">$(MSBuildProjectExtensionsPath)basalt-razor/net11-migration</RestorePackagesPath>
</PropertyGroup>
```

Restore with SDK 11 and check that `obj/project.assets.json` selects
`lib/net11.0/Basalt.Razor.Vb.AspNetCore.dll` for MVC or Razor Pages.
If the project already sets a custom package cache, use a fresh path in
that configuration instead.

## License and support

Basalt is MIT licensed; the complete license is included as `LICENSE`.
Third-party dependencies retain their own licenses. Source, build instructions
and issues: https://github.com/montagnamarco/basalt.
