# Reference images from Windows

Draws the scenarios of `Scenarios.cs` with Microsoft's GDI+ and writes, next to
the executable, a `goldens` folder with one PNG per scenario and
`measurements.json` (font metrics and `MeasureString` results).

Build the Windows executable from any system:

```
dotnet publish tests/Basalt.Drawing.Goldens -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/goldens
```

Run `artifacts/goldens/Basalt.Drawing.Goldens.exe` on Windows (a virtual machine
with the repository's folder shared works). It writes one PNG per drawing
scenario plus `measurements.json` under `artifacts/goldens/goldens/`.

Each PNG is named `<scenario>.png`; the measurement file contains the font and
`MeasureString` results plus environment metadata (Windows/runtime, process
architecture, bitmap DPI and pixel format, and each scenario's frame size).
The source scenarios are in `Scenarios.cs`; the executable uses those same
scenarios with Microsoft's `System.Drawing` and does not reference Basalt.

Copy the generated directory's contents into
`tests/Basalt.Drawing.Tests/Goldens/`, or point tests at the directory directly:

```powershell
$env:BASALT_DRAWING_GOLDENS_DIRECTORY = 'C:\path\to\goldens'
$env:BASALT_REQUIRE_DRAWING_GOLDENS = '1'
dotnet test tests/Basalt.Drawing.Tests
```

Without the requirement variable, absent PNGs skip as before. Setting
`BASALT_REQUIRE_DRAWING_GOLDENS=1` makes a missing PNG fail, so a conformance
run cannot silently pass without its Windows oracle.

Set `BASALT_DRAWING_DIFF_DIRECTORY` to a local directory to save `.ours.png`
and `.expected.png` evidence for failed comparisons. The pixel assertions and
tolerances remain unchanged when evidence is enabled.
