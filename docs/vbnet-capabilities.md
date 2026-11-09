# VB.NET capability contract

The implementation target is Visual Studio 2026 Community on Windows, using
modern .NET 10 VB console applications, class libraries and WinForms projects.
This contract measures editing, navigation, design, build, debugging, testing
and local packaging. It does not imply equality with every Visual Studio
workload or an Enterprise edition feature set.

.NET Framework 4.8.1, non-SDK projects, native Windows controls and COM/ActiveX
form a separate compatibility track. Their execution on Windows and migration
to portable .NET must be evaluated separately. macOS and Linux portability is
an additional Basalt target, with explicit limits for native Windows APIs.

## Evidence rules

Supported means the named journey has passing evidence on a recorded platform.
Partial means a working subset with listed limits. Unverified means evidence
has not been recorded; an API or a menu entry alone does not change that state.
Skipped tests do not establish support. Results below are local macOS results
unless a CI artifact identifies another environment.

| Workflow | State and runnable evidence | Remaining acceptance work |
| --- | --- | --- |
| VB completion, signatures and diagnostics | Roslyn implementation; `VisualBasicCompletionCorpusTests` covers Handles/WithEvents, Implements, enum values, named arguments, generics, extension methods, LINQ, XML expressions, incomplete declarations, cross-file symbols and conditional constants. Existing editor journeys cover Overrides. | Expand real project journeys and record latency during typing and solution reload; [initial synthetic measurements](vbnet-performance.md) are local macOS evidence. |
| Chord shortcuts | Editor journeys, custom case/spacing and comma keys, prefix conflict warnings and two-key recording in Settings; `EditorShortcutSchemeTests`, `ShortcutSettingsTests`, `KeyboardShortcutRowTests`. | Record native desktop keyboard/layout checks on Windows and Linux. |
| Source F12 | Existing `RoslynProviderTests.FindsWhereASymbolIsDeclared` and Razor navigation journeys. | Source Link and external source retrieval remain separate work. |
| Metadata F12 | Read-only VB declarations, with `MetadataNavigationTests` and `MetadataNavigationJourneyTests` resolving actual positions. | No decompilation or original method implementation is claimed; document API edge cases and reference-version changes. |
| Refactorings and cleanup | Existing preview, transaction and code cleanup tests. `LinkedProjectRenameTests` verifies shared declarations, both projects' references, unsaved text, unique physical-file previews and prospective compilation. Conflicting linked snapshots are refused by `RefactoringPhysicalFileTests`. | Other multi-project refactorings, conditional-context conflicts and solution-wide undo journeys. Native case-sensitive filesystem evidence remains incomplete. |
| Rename from the editor menu | `OrdinaryRenameTransactionTests` exercises the actual modal preview with unsaved nonactive buffers, stale edits and directory aliases. Accepted changes remain in editor buffers until saved. Newly opened targets retain native per-file Undo/Redo for the committed first edit; existing editor histories remain intact. History is offered only after the transaction succeeds, and stale pending history is discarded. Duplicate physical tabs and dirty Razor views are refused. | One solution-wide Undo, in-memory Razor view participation, generic structural refactorings and Explorer rename are separate work. Native case-sensitive volume evidence remains incomplete. |
| Linked source buffers | `LinkedProjectBufferTests` verifies that an unsaved physical file is updated in both owning projects, including after reload. Separate project members prove each consumer uses its own context; disk content stays unchanged. | Explicit editor context selection for linked files and additional refactoring/undo journeys remain separate acceptance work. |
| SDK project build and test discovery | Existing build, project-context and `TestExplorerRefreshFixTests` journeys. | Full matrix of target frameworks, conditional imports and configurations. |
| Selected build configuration | `LanguageServiceConfigurationTests` checks Debug/Release conditional Compile items on open, awaited changes, rapid selection, hidden toolbar choosers, live diagnostics and rejection of old diagnostic results. `ProjectBufferRestoreTests` checks closing/replacing tabs during reload against real completion results and unchanged disk files. | Native Windows/Linux evidence, solution configuration/platform mappings, custom configuration discovery and target-framework selection. |
| Conditional compilation in the editor | `VisualBasicProjectConstantsTests` verifies constants from imports and build targets, typed strings, both parse-option locations, multiple target frameworks and failed capture preservation. Constants come from the existing design-time compiler invocation. | Native Windows/Linux evidence and response-file-dependent inputs remain acceptance work. Missing or ambiguous recovery preserves existing options and emits a load warning. |
| Basic managed debugging | Real netcoredbg watch and handled-exception probes; see [measurements](debugger-capabilities.md). | Broader VB semantics, mutation, threads, external sources and per-exception rules. |
| Conditional breakpoints and startup | `ParserBackedBreakpointConditionTests` measures direct VB precedence and integer bitwise conditions against real adapter controls. `BreakpointPreparationLifetimeTests` and `DebuggerStartupLifetimeTests` cover delayed preparation, initialization, adapter exit and an old attach refusal after restart. Preview tests check background translation and stale/closed publication. | Typed call/index binding, `MyClass` semantics, broader expressions and native platform/runtime evidence remain incomplete. |
| Paused Immediate assignment | Literal assignment to an unambiguous writable local in a selected VB frame; `ImmediateLocalAssignmentTests` and real delayed-reply `ImmediateAssignmentLifetimeTests`. | Exception stops, computed values, members, indexed targets and general statements remain unsupported; other platforms and runtime versions need evidence. |
| Normal-run Hot Reload | Existing `HotReloadRunTests` and `HotReloadSessionTests`; supported method-body updates only. | Separate debugger Edit and Continue work with active statement and PDB evidence. |
| WinForms design and portable runtime | Existing designer save/round-trip tests, behavioural and pixel regression tests. | Full native Windows conformance corpus and third-party control compatibility. |
| Windows conformance oracle | Dedicated `conformance.yml` records references on Windows and requires them on Windows, macOS and Linux. Missing references must fail. | The workflow's successful Windows recording and actual cross-platform comparisons must be established from CI artifacts. |
| NuGet references | Package search, paging, versions and reference editing. Configured enabled anonymous HTTPS V3 sources have a selector; `NuGetConfiguredSourcesTests` uses an explicit synthetic CLI configuration, and `ReferencesPackageSourcesTests` covers switching, stale replies and catalog lifetime. HTTPS indexes reject insecure or credential-bearing resource URLs. `PackageNestedVersionTests` verifies literal attribute/child-version editing with synthetic SDK metadata and staged dialog acceptance. `ReferencesInstalledPackageVersionsTests` covers explicit version lookup, preserved fields, staged Add and delayed replies. | Authenticated, V2 and local feeds; effective restore overrides/source mapping; solution updates/consolidation, central versions and audit UI. |
| Restored NuGet dependencies | A read-only window shows restored packages, direct/transitive/implicit classification and dependency versions per target/RID. `RestoredPackageSnapshotReaderTests` includes an offline SDK oracle with synthetic local packages and temporary config/cache; `RestoredDependenciesDialogTests` covers the routed action, refresh/close races, target retention, unchanged files and minimum-size raster pixels. | Default `obj/project.assets.json` only; snapshot data can differ from current project edits. Custom assets paths in the UI, packages.config, live auditing and native Windows/Linux verification remain incomplete. |
| Settings and resources | Existing generated-code compatibility and persistence tests remain. `VisualBasicSettingsGenerationTests` covers saving scalar settings into an existing standard VB designer, byte-preserved encoding/boilerplate, two-root compilation and in-memory value conversion, plus stale-input and collision refusals. Config tests read synthetic mapped executable/machine configurations; batch tests exercise move failures, guarded rollback and external changes. `VisualBasicSettingsMetadataTests` uses synthetic SDK oracles for configuration selection and copy rules. | Regeneration has the strict scope below; a visual Settings designer, new output creation, arbitrary project dependencies/configuration and Data Sources/typed DataSet authoring remain incomplete. |
| XSD and Data Sources | The generic XML schema item template is validated by `AddItemTemplateBuildTests`. XSD files use XML highlighting and XML file/icon selection; `XmlSchemaEditorTests` measures real editor glyph colours and loads the explorer from disk. | Typed DataSet, TableAdapter and Data Sources authoring/regeneration are not established. Existing generated typed VB still needs a provenance-documented compatibility fixture; untyped DataTable binding tests do not establish that support. |
| Distribution and diagnostics | Existing executable publishing and local package/archive generation. | Installers, signing, updates, profiling, dump analysis and target-specific deployment profiles. |

Package browsing lists configured sources from the project directory using the [NuGet CLI configuration hierarchy](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-list-source). It does not rewrite restore settings or silently add nuget.org when discovery fails or no supported source is enabled. Project/solution restore context and MSBuild overrides can differ; no live private-feed or user-configuration-hierarchy test is claimed.

The explicit **Load versions** action queries the selected source for the installed or typed package ID while retaining the entered version. Selecting an installed package alone makes no catalog request. Choosing a returned version and applying **Add** remain separate actions; lookup does not stage a project edit. Input/source changes and closing the dialog invalidate pending results and errors. The minimum-size layout is checked with raster pixels as well as control bounds; native Windows/Linux UI verification remains outstanding.

Package version edits preserve the current project text and update the existing literal `Version` attribute or child element, including inline declarations. Conditional, computed, duplicate and nonliteral-selector cases are refused with feedback. Removal retains the existing line-based path only after XML proves that it covers exactly one isolated item; inline or ambiguous removals are refused. Imported overrides and effective restore results are outside this project-text editing contract; central package version ownership remains unchanged. Tests use synthetic SDK evaluation without restoring packages or contacting feeds.

The restored-dependency view reads assets schemas 3 and 4 and keeps target aliases separate, following [NuGet’s assets-format change](https://github.com/NuGet/Home/blob/dev/accepted/2025/Multiple-Equivalent-Framework-Support-TFM-As-Aliases.md). Its resolved versions and classifications describe the last restore, including the project metadata stored there. An uncertain framework mapping is shown as **Not classified**. The reader verifies the project identity without traversing paths supplied by the JSON and does not start a restore or query a feed.

The bounded snapshot reader accepts up to 64 MiB, 256 targets, 4096 entries per target and 512 dependency edges per package, with 100,000 emitted package/edge records overall. Intermediate indices are bounded too. Concurrent-write detection is best effort and cancellation is cooperative; no hard deadline or atomic file snapshot is claimed. The new view’s runtime path reads files only; its SDK restore oracle is confined to synthetic local packages, explicit temporary configuration and temporary caches.

Settings regeneration currently requires a single recognized `SettingsSingleFileGenerator` item, an existing standard `My.MySettings` output and a supported single-target SDK evaluation. It updates String, Boolean, primitive numeric, Char, DateTime and TimeSpan properties using invariant defaults. It preserves the remaining class/module text, including existing shutdown code; the new tests do not read or write the user’s configuration. Recognized existing standard `userSettings`/`applicationSettings` sections in App.config can be updated in the same save, after proving the default settings class/group identity. Existing declarations and scope sections are required; unknown entries and text outside owned section edits are preserved. Custom providers, group/key initialization and ambiguous configuration are refused. String defaults support compiler-verified tab and line-break constants.

Generation refuses open output tabs, ambiguous/changed inputs, conditional-name conflicts, custom property bodies/comments, unsupported serialization, custom configuration handlers/indirection and copied configuration inputs. Project/package references and custom compiler inputs are outside this first scope; assembly references must be explicitly non-copy-local. The SDK selector runs in a fixed isolated project; user-project queries are [target-free MSBuild evaluations](https://learn.microsoft.com/en-us/visualstudio/msbuild/evaluate-items-and-properties?view=visualstudio), not a sandbox for project expressions. A refused generation is reported separately from the saved settings file. Publication stages each changed file and a private before-image, validates snapshots and moves on the final UI turn. A move failure triggers guarded rollback; newer external edits are preserved and incomplete restoration receives a distinct warning. Multiple moves are not an atomic transaction or a cross-process compare-and-swap. Unix staging privacy is exercised locally. Settings output publication is currently refused on Windows before staging: preserving destination permissions and recovering native replacement failures need a Windows implementation and runtime proof. The source .settings file is still saved, with a generated-output-not-updated message. Destination ACL/owner preservation on Unix is not claimed.

## Required conformance artifacts

The Windows recording job produces Forms behaviour, Forms visual and Drawing
references, together with the commit, runner image, Windows version, .NET
details, theme and Microsoft Sans Serif font identity. Its reference DPI is 96.
The comparison jobs require both `BASALT_REQUIRE_FORMS_GOLDENS=1` and
`BASALT_REQUIRE_DRAWING_GOLDENS=1`; they retain TRX results and image evidence.

See the [Forms recorder](../tests/Basalt.Forms.Goldens/README.md) and
[Drawing recorder](../tests/Basalt.Drawing.Goldens/README.md) for reproduction.
The ordinary suite can still run without external references. Its passing
smoke tests must not be described as a passing native conformance comparison.

## Completion criteria

Every added capability needs a reproducible failing witness before its fix,
an affected regression run, review evidence and a recorded commit/platform.
Rendering claims require raster comparisons; navigation claims require the
reported position to resolve the intended symbol. Debugger claims require a
real adapter and program, with bounded waits and exact observed values.

Large-solution responsiveness needs a fixed corpus and machine specification
before a latency budget is selected. Do not infer cross-platform results from
this Mac or summarize overall parity as an unsupported percentage.
