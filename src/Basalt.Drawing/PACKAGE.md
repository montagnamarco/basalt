# Basalt.Drawing

A SkiaSharp implementation of `System.Drawing.Common` for .NET 10 applications
on Windows, macOS and Linux. Use it for image generation and drawing without
installing the Basalt IDE or a UI toolkit.

This package shares its version with `Basalt.WinForms`, which depends on it.
Version 0.1.0 is a preview: API compatibility and platform-specific behavior
must be checked against the operations your application uses.

## Getting started

```xml
<ItemGroup>
  <PackageReference Include="Basalt.Drawing" Version="0.1.0" />
</ItemGroup>
```

```vb
Imports System.Drawing
Imports System.Drawing.Imaging

Module Program
    Sub Main()
        Using image As New Bitmap(320, 120)
            Using canvas = Graphics.FromImage(image)
                canvas.Clear(Color.White)
                canvas.FillRectangle(Brushes.SteelBlue, 20, 20, 280, 80)
            End Using
            image.Save("example.png", ImageFormat.Png)
        End Using
    End Sub
End Module
```

Target `net10.0`. This package supplies the `System.Drawing.Common` assembly;
do not also reference Microsoft's package of that name. Native SkiaSharp
assets are NuGet dependencies; Linux machines also need the native system
libraries required by SkiaSharp.

## Scope

The package implements managed drawing, images, fonts and related drawing
APIs. It does not make Windows device contexts, GDI handles, printer drivers
or other Win32 integrations portable. `Basalt.WinForms` supplies the UI layer;
the visual designer is distributed with Basalt IDE, not with this runtime.

## License and support

MIT; the complete license is included as `LICENSE`. Dependencies retain their
own licenses. Source and issues: https://github.com/montagnamarco/basalt.
