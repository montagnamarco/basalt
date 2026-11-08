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
- Linux: a graphical session and the native system libraries required by
  Avalonia, SkiaSharp and any web-view functionality must be available.

The archive includes the .NET runtime for its target platform. Install the
.NET 10 SDK separately to build and run projects. Install netcoredbg separately
for debugging; set `BASALT_NETCOREDBG` to its executable or place it under
`~/.basalt/debugger/<rid>/`. The adapter is not bundled in this archive.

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
adapts the build temporarily to .NET 10 and Basalt.Forms; it does not rewrite
the project to achieve portability. Build output is isolated in `bin/basalt`
and `obj/basalt`. Choose the startup project, build, and run without debugging
before configuring a debugger.

A non-SDK .NET Framework project needs migration to SDK-style modern .NET
first. Native Win32/COM/ActiveX dependencies and Windows-specific application
code still need porting. Opening the original project with a bare `dotnet run`
outside Basalt does not apply the IDE's temporary build adaptation.

The `WinFormsPackages` directory contains the matching `Basalt.WinForms` and
`Basalt.Drawing` NuGet packages for the IDE's local package source. These are
runtime libraries, separately usable without the IDE. They do not make Win32,
COM, ActiveX or native window-handle integrations portable.

The packages are previews; validate the controls and platform integrations
your application uses. A packaged application is not evidence that all its
features have been tested on every target operating system.

## License and support

Basalt is MIT licensed; the complete license is included as `LICENSE`.
Third-party dependencies retain their own licenses. Source, build instructions
and issues: https://github.com/montagnamarco/basalt.
