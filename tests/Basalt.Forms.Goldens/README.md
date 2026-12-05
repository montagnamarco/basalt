# Reference behaviour and painting from Windows

Runs the scenarios of `Scenarios.cs` and `VisualScenarios*.cs` against
Microsoft's own `System.Windows.Forms` and writes, next to the executable, a
`goldens` folder with:

- `behaviour.json`: one entry per `Scenarios.cs` scenario, each the list of
  lines it produced (event names in the order they fired, then the final
  state it read; a scenario that throws instead records a single
  `"throws <ExceptionType>"` line).
- `visual/<name>.png`: one bitmap per `VisualScenarios.cs` scenario, painted
  under the classic (Windows 2000) theme — `EnableVisualStyles` is never
  called, and `Application.VisualStyleState` is forced to `NoneEnabled` before
  any control is created, so the comparison is against the same flat look
  Basalt.Forms itself paints.
- `visual/manifest.json`: for every visual scenario, its name, its painted
  width and height, and the text rectangles (in control coordinates) where
  rasterised glyphs land — GDI and Skia draw text differently, so the test
  only reports mismatches there instead of asserting on them.

Build the Windows executable from any system:

```
dotnet publish tests/Basalt.Forms.Goldens -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/forms-goldens
```

Run `artifacts/forms-goldens/Basalt.Forms.Goldens.exe` on Windows (a virtual
machine with the repository's folder shared works: the output lands back
here), then copy:

> Run it with the Windows display scale at **100% (96 DPI)**: at any other
> scale WinForms scales fonts and metrics and every bitmap changes size. In
> Parallels, set the virtual machine's display to "Scaled" (not "Retina"/
> "Best for Retina") and check Settings > System > Display > Scale = 100%.


- `artifacts/forms-goldens/goldens/behaviour.json` into
  `tests/Basalt.Forms.Tests/Goldens/behaviour.json`.
- `artifacts/forms-goldens/goldens/visual/` (every PNG plus `manifest.json`)
  into `tests/Basalt.Forms.Tests/Goldens/Visual/`.

`ConformanceSmokeTests` always runs every behaviour scenario and renders every
visual scenario. The visual smoke cases read the resulting pixels, and the
behaviour smoke cases allow exceptions to fail the test directly. This keeps
the no-oracle smoke checks separate from comparison against Microsoft's
recordings.

Run just the smoke checks with:

```
dotnet test tests/Basalt.Forms.Tests --filter "FullyQualifiedName~ConformanceSmokeTests"
```

`BehaviourGoldenTests` and `VisualGoldenTests` skip their comparisons when the
corresponding Windows oracle is missing. Set `BASALT_REQUIRE_FORMS_GOLDENS=1`
for a conformance run that must fail when an oracle is absent:

```
BASALT_REQUIRE_FORMS_GOLDENS=1 dotnet test tests/Basalt.Forms.Tests --filter "FullyQualifiedName~BehaviourGoldenTests|FullyQualifiedName~VisualGoldenTests"
```

In PowerShell, set the environment variable for the command like this:

```
$env:BASALT_REQUIRE_FORMS_GOLDENS = "1"
dotnet test tests/Basalt.Forms.Tests --filter "FullyQualifiedName~BehaviourGoldenTests|FullyQualifiedName~VisualGoldenTests"
```

## CI conformance gate

`.github/workflows/conformance.yml` records both Forms and Drawing references
on a Windows runner for .NET 10 and .NET 11, then compares each recording
with the matching target on Windows, macOS and Linux. It requires a 96 DPI Forms recording
and sets both oracle requirement variables, so missing references fail the
comparison. The artifacts `windows-conformance-oracles-net10.0` and
`windows-conformance-oracles-net11.0` retain the recordings,
recorder environment metadata, commit and runner image identifiers, installed
Windows font registry, Windows theme settings and `dotnet --info` for 30 days.
The recorder's environment file records its classic rendering theme; the
runner's theme settings describe the host, not the mode used for painting.

For a local comparison without copying files into the repository, set
`BASALT_FORMS_GOLDENS_DIRECTORY` to a directory containing `behaviour.json`
and a capitalized `Visual` directory containing the manifest and PNGs. The
recorder writes `visual` in lowercase; preserve the capital `V` when copying to
a case-sensitive filesystem. Set `BASALT_FORMS_DIFF_DIRECTORY` to retain the
visual summaries and images. The CI artifacts `conformance-results-<os>-<framework>` retain
these and test results, including on failure. A passing gate covers the
existing scenarios and their specified text exclusions; it does not establish
full WinForms parity. Runner changes can alter the baseline, so compare the
archived environment metadata when investigating differences.
