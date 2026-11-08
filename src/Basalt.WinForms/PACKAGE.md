# Basalt.WinForms

Windows Forms for .NET on **Windows, macOS and Linux**. The package carries
assemblies with the names and the public API of Microsoft's own
(`System.Windows.Forms`, `System.Windows.Forms.Primitives`,
`Microsoft.VisualBasic.Forms`, `System.Windows.Extensions`, `Accessibility`).
Controls are drawn with Avalonia and SkiaSharp. Version 0.1.0 is a preview:
compatibility varies by API and by platform, so validate the controls and
integrations used by your application before deployment.

## Use it

Add the package to a `net10.0` Visual Basic or C# project, with no
`-windows` suffix on the target framework:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Basalt.WinForms" Version="0.1.0" />
  </ItemGroup>
</Project>
```

```vb
Imports System.Windows.Forms

Public Class MainForm
    Inherits Form

    Public Sub New()
        Text = "Hello"
        Dim button As New Button With {.Text = "Click me", .Left = 20, .Top = 20}
        AddHandler button.Click, Sub() MessageBox.Show("Hello from Basalt.WinForms")
        Controls.Add(button)
    End Sub
End Class
```

Then start it as usual (`Application.Run(New MainForm())`). Designer files
(`*.Designer.vb`, `*.Designer.cs`) and compatible `.resx` resources from Visual
Studio can be reused with the implemented managed APIs.

When opening an existing SDK-style Windows WinForms project in Basalt IDE on
macOS or Linux, keep its original `net*-windows` target and `UseWindowsForms`
setting. The IDE supplies temporary build properties and isolates its output;
it does not require the standalone project changes shown above. The .NET 10
SDK must be installed. A bare `dotnet run` outside Basalt does not receive
that adaptation.

Old non-SDK .NET Framework projects require migration to SDK-style modern
.NET before building on macOS/Linux. Native Windows integrations and
incompatible third-party dependencies still require porting.

The package includes the Microsoft `System.Configuration.ConfigurationManager`
dependency used by Visual Studio-generated `My.Settings` and
`Properties.Settings` classes. An application using those generated classes
does not need an extra reference just to obtain `ApplicationSettingsBase`.
Projects that explicitly pin an older ConfigurationManager version may need
to align that version with Basalt's dependency.

`Basalt.Drawing` (`System.Drawing.Common` on SkiaSharp) is a dependency and
is also published on its own, for programs that only draw.

## What is and is not supported

- Supported: the controls, layout, data binding, dialogs, clipboard,
  drag and drop, resources and the Visual Basic `My` and `MsgBox` layer, on
  Windows, macOS and Linux. Controls are drawn by the package, not by the
  operating system, so they follow one look on every platform.
- Not supported: what is the Win32 API itself. Native window handles and
  `WndProc`/`DefWndProc` message handling, `CreateParams`, P/Invoke that
  needs an `HWND`, ActiveX and COM controls (`AxHost`), and the Internet
  Explorer based `WebBrowser` engine. Code that depends on them has to be
  ported; code that stays inside the public WinForms API does not.
- The assemblies reproduce Microsoft's public API and add none; the
  repository's tests check the surface against it.
- No XML documentation ships with the package yet; IntelliSense falls back
  to Microsoft's documentation of the same API.

Source and issues: https://github.com/montagnamarco/basalt

## Designer and license

This is a runtime package; it does not install a visual designer into Visual
Studio or another IDE. The WinForms designer is included in the separate
Basalt IDE distribution. Basalt IDE is not needed to build applications that
reference this package.

MIT; the complete license is included as `LICENSE`. Dependencies retain their
own licenses.
