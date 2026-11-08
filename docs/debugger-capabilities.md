# Debugger capability measurements

This is an initial measurement, not a Visual Studio parity claim. The watch
probe builds a small VB `net10.0` console program with portable symbols, stops
at a source breakpoint and evaluates expressions through Basalt's debug service
and a real netcoredbg process. Basalt translates VB expressions into candidate
adapter expressions, so a passing result measures the combined path, not native
VB evaluation by netcoredbg. The probe checks exact values and bounds the build
and debug operations. A missing adapter skips the test; a skip is not evidence.

Run from the repository root, with .NET 10 and netcoredbg installed and
`BASALT_NETCOREDBG` set if the adapter is not in a location found by Basalt:

```sh
dotnet test tests/Basalt.Tests --filter 'FullyQualifiedName~DebuggerCapabilityProbeTests'
```

## Observations

On 2026-11-08, macOS 27.0 arm64, .NET SDK 10.0.401 / runtime
10.0.12 and netcoredbg `3.2.0-1 (9744e1f, Release)`, the watch probe
passed at repository revision `acff6a2` with the new probe in the working
tree. The adapter was discovered at Basalt's local debugger location. The
existing handled-exception journey also passed in the same environment:

```sh
dotnet test tests/Basalt.Tests --no-build --no-restore --filter 'FullyQualifiedName~DebuggerCapabilityProbeTests'
dotnet test tests/Basalt.Tests --no-build --no-restore --filter 'FullyQualifiedName~WithBreakWhenThrownOnAHandledExceptionStopsAtTheThrowAndSaysWhatWasThrown'
```

Build the test project first when using `--no-build`. The watch probe passed
one test without skips; the exception journey passed one test without skips.

| Area | Evidence and limits |
| --- | --- |
| VB watch expressions | The probe returned the expected values for a local, `Mod`, `<>`, array indexing, `Not`, `AndAlso`, string concatenation, `CStr` and string `Length`. |
| Value editing and Immediate statements | Basalt currently refuses statements in a paused Immediate session; direct adapter mutation is unprobed. This is not evidence of an adapter limitation. |
| Exceptions | Enabling break-on-thrown stopped at a handled `InvalidOperationException` and reported its type and message in the existing UI journey. Per-exception rules and other filter behavior remain unprobed. Basalt exposes broad thrown and user-unhandled settings. |
| Threads and source loading | Unprobed beyond stopping and reading the frame at a local source breakpoint. Thread switching, source retrieval and external symbols are unverified. |
| Runtime, architecture and OS | Only combinations explicitly recorded above are measured. Windows, Linux, other macOS architectures and other runtimes/adapters are unverified. |
| Edit and Continue | Debugger Edit and Continue is unprobed; normal-run Hot Reload is a separate feature. |

The expression corpus does not establish VB language equivalence. In particular,
`Nothing`, casts, `TypeOf`, default properties, LINQ, `Option Compare`, late
binding, escaped identifiers, asynchronous frames, iterators and closures need
separate real-program probes. A future capability study should exercise direct
adapter mutation, exception filters and multiple threads, and record adapter,
runtime, OS and architecture for every result.
