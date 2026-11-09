# Visual Basic language service measurements

`LanguageServicePerformanceTests` is an opt-in measurement harness. It records
opening, first completion after opening, ten warm completion requests and one
document diagnostic request through `RoslynLanguageService`. It verifies that
the authored documents belong to the loaded solution and that completion
resolves a member declared in another source file.

The version 1 synthetic corpus has these fixed sizes:

| Name | Projects | Documents per project | Authored documents |
| --- | ---: | ---: | ---: |
| Small | 1 | 10 | 10 |
| Medium | 5 | 50 | 250 |
| Large | 20 | 100 | 2,000 |

Projects are independent VB libraries targeting .NET 10 with `Option Strict
On`. Each file declares one class with a property and a method referencing a
type from another file. Completion and diagnostics target the first project.
The larger solutions measure loading more projects and editing a project
with more files; they do not model a graph of project references, NuGet
packages, designers, analyzers or a real business application.

Run this harness alone, after building the test assembly, with an absolute
output path whose parent exists:

```sh
BASALT_LANGUAGE_SERVICE_BENCHMARK_REPORT=/tmp/basalt-language-benchmark.json \
BASALT_BENCHMARK_REVISION=your-commit \
BASALT_BENCHMARK_MACHINE='your CPU model and RAM' \
BASALT_BENCHMARK_SDK=your-sdk-version \
dotnet test tests/Basalt.Tests --no-build --no-restore \
  --filter FullyQualifiedName~LanguageServicePerformanceTests
```

The JSON records the corpus version, time, OS, process architecture, runtime,
logical processor count, supplied machine/SDK/revision identity, raw timings
in milliseconds and workspace load warnings. An unset report path skips the
test in ordinary runs. The opt-in run verifies meaningful results but imposes
no latency threshold; it fails if the corpus is not loaded or completion is
incorrect. The whole run is bounded by five minutes.

First completion means the first request in a newly opened solution within
this process. It is not an OS-cold measurement: earlier scenarios may warm
SDK and filesystem caches. Warm samples reuse the same edited text and do
not simulate rapid typing, cancellation, UI dispatch or project reload.
The diagnostic measurement covers one document, not solution-wide background
diagnostics. Record repeated runs and variability before selecting budgets.

Responsiveness during typing and solution reload, representative project
graphs and Windows/Linux baselines remain separate acceptance work in the
[capability contract](vbnet-capabilities.md).

## First recorded baseline

Measured on 2026-11-09, Apple M5 Pro with 48 GiB RAM, macOS 27 arm64,
18 logical processors, SDK 10.0.401 and runtime 10.0.12. This isolated run
used the reviewed constants-recovery implementation and had no workspace
load warnings. The test passed in six seconds. Values below are milliseconds.

| Corpus | Open | First completion | Warm completion median, 10 requests | Document diagnostics |
| --- | ---: | ---: | ---: | ---: |
| Small | 802.93 | 319.52 | 9.22 | 43.01 |
| Medium | 1050.19 | 85.53 | 8.85 | 4.35 |
| Large | 3105.83 | 107.20 | 10.63 | 4.41 |

The [raw baseline](vbnet-performance-baseline.json) records every warm sample,
environment metadata and Git blob IDs for the measured implementation. The
run was made from the working tree based on `71c89e2`; the source blob IDs
identify the exact files measured before their local commit. This single run
establishes a reproducible starting point. Repeated runs, realistic project
graphs and native UI typing measurements are still required before setting
acceptance budgets or comparing platforms.
