# Basalt agent instructions

Shared workflow: [SKILLS.md](SKILLS.md), read once per session. Claude Code
routing: [CLAUDE.md](CLAUDE.md). These repository rules take precedence. Load
the references below only when the task needs them.

## Boundaries (every tier; delegation grants nothing)

- Never publish anything: no `dotnet nuget push`, no `vsce publish`, no Visual
  Studio Marketplace or JetBrains Marketplace upload, no GitHub release. Never
  push without explicit user authorization. Propose the command instead.
- Never read or print API keys: the AI panel stores them in the OS keychain or
  DPAPI (`src/Basalt.Workspace/Ai/ApiKeyStore.cs`); tests never call a real
  model provider.
- Work on `master` unless told otherwise; preserve unrelated edits.
- Do not add, remove or upgrade NuGet, npm or Gradle dependencies, add
  projects to `Basalt.slnx` or create new top-level directories without
  authorization. Versions shared by several projects (`AvaloniaVersion`,
  `RoslynVersion`, package `VersionPrefix`) live in `Directory.Build.props`.
- Do not remove or weaken tests without approval. Do not install global tools,
  `dotnet new` templates or IDE extensions on the user's machine unasked.
- Working plans live in ignored `docs/planning/`; never commit them.

## Critical invariants (diff touching them: critical-reviewer before commit)

Source mappings and `#ExternalSource` blocks; the shape of generated classes;
the parser grammar and parser/language-server agreement; LSP position
encoding; the debugger protocol and debugger state shared between the adapter
thread and the UI thread; Roslyn work kept off the interface thread.

## Domain invariants

- **One parser everywhere.** The compiler (`Basalt.Razor.Vb`), the source
  generator, the language server and the IDE run the same parser. Never add a
  second opinion about the language (a regex, a grammar-only rule) where the
  parser can answer. TextMate grammars only colour until semantic tokens arrive.
- **Source mappings are load-bearing.** Every VB fragment taken from a template
  carries a mapping and an `#ExternalSource` directive. An off-by-one does not
  crash: it makes IntelliSense describe the token next door and breakpoints bind
  to the wrong line. Any change to a writer needs a round-trip mapping test.
- **Generated class shape is a public contract.** Views inherit
  `RazorPage(Of TModel)`, pages carry `[RazorCompiledItem]`, components derive
  from `ComponentBase`. ASP.NET Core and Blazor discover them unmodified; the
  integration surface is `AddVbViews()` and nothing is forked.
- **Compile time, not run time.** `.vbhtml`/`.vbrazor` become classes in the
  user's assembly. `.vbpage` in development is the only deliberate exception.
- **Roslyn stays off the interface thread.** Completion, diagnostics,
  classification and refactorings run in the background and marshal results to
  the Avalonia dispatcher.
- **Packages do not depend on the IDE.** `Basalt.Razor.Vb*` and the templates
  must work in Visual Studio, Rider and VS Code without Basalt installed.
- LSP positions are UTF-16 code units, lines and columns zero-based; template
  mappings are one-based. Convert at one boundary only.

## Coding essentials

- C# on net10.0 (`Basalt.Razor.Vb` is netstandard2.0 because it runs inside the
  compiler), nullable enabled, file-scoped conventions of the surrounding file.
  VB for samples, templates and the sample plugin. Kotlin for the Rider plugin,
  TypeScript for VS Code.
- Code, identifiers and comments are English. User-facing IDE strings go
  through `src/Basalt.Core/Localization` resources, never literals; Italian
  leftovers are defects to fix when touched.
- Readability over brevity; comments explain *why* and what was measured. The
  large shell files (`MainWindow.axaml.cs`, `CodeEditor.cs`, `DesignSurface.cs`)
  should shrink: put new features in their own class, not in them.
- Tests must fail without the change. When fixing a defect, reintroduce it once
  to prove the test catches it. Rendering claims are proved by rasterising and
  reading pixels; mapping claims by resolving a real position.

## Code style (every agent; Codex tends to break it, check before finishing)

- Names say what a value is or does: `visibleLineCount`, `pendingBreakpoints`,
  `MapTemplateToGenerated`. No `tmp`, `res`, `data`, `obj`, `x`, `i2` or
  unexplained abbreviations; loop indices only for short index loops.
- Split a function into blocks of a few related statements separated by one
  blank line, each doing one step; a block that needs a heading comment and
  runs past ~15 lines is a new well-named function.
- One statement per line. No chained ternaries, no side effects inside
  conditions, no long LINQ or call chains on one line: break them one call
  per line. Early return instead of deep nesting.
- Comments are full English sentences that explain why, the constraint or
  what was measured, never a restatement of the code. XML doc comments on
  public members of the packages (`Basalt.Razor.Vb*`).
- Match the file you are in: brace style, `var` use, field prefixes, member
  order, file-scoped namespaces, async naming. When in doubt copy the nearest
  similar class instead of inventing a convention. Format by hand: there is no
  `.editorconfig`, so `dotnet format` would apply its defaults and reformat
  whole files.
- No dead code, commented-out code, debug output or TODOs without an owner.

## Delegation seams

Good delegate tasks: one editor extension (`extensions/vscode-vbrazor`,
`extensions/vs-vbrazor`, `extensions/rider-vbrazor`), one language-server
handler, one designer feature, one project template, a scouting question, a
review. Keep with the owner: `Basalt.Razor.Vb` parsing and source mapping, the
shape of generated view/component classes.

## Codex routing (checked 2026-09-27; the live model list wins)

Prefer the cheap tiers and hold quality with contracts and review:
`gpt-6-luna` for scouting and changes with a spec and a pattern to copy,
`gpt-5.6-terra` as owner, for changes needing judgment and for ordinary review,
`gpt-6-sol` only for a large package with a settled design, `gpt-6-astra` only
for critical review or hard diagnosis. Profiles: [Codex adapter](docs/agent-codex.md).
Claude IDs and agents apply only in Claude Code.

## Reference map

| When needed | Read |
| --- | --- |
| Claude delegation troubleshooting | [Claude adapter](docs/agent-claude.md) |
| Codex profiles and delegation | [Codex adapter](docs/agent-codex.md) |
| Planning, handing off, recording evidence | [Workflow templates](docs/agent-workflow.md) |
| Razor for VB language, packages, templates | [README.md](README.md) sections on `.vbhtml`, Blazor, `.vbpage` |
| Editor extensions state | `extensions/README.md` and each extension's README |
| QuickBASIC cross-compiling | `src/Basalt.QuickBasic/CROSS-COMPILING.md` |

## Checks and local work

- Build: `dotnet build Basalt.slnx`; run the IDE: `dotnet run --project src/Basalt.Shell`.
- Tests: `dotnet test tests/Basalt.Tests` narrowed with
  `--filter "FullyQualifiedName~ClassName"`; HTTP integration:
  `dotnet test tests/Basalt.Web.Tests`. Debugger tests are skipped unless
  netcoredbg is found (`BASALT_NETCOREDBG`, `~/.basalt/debugger/<rid>/`, PATH).
- Packages: `build/pack.sh` (macOS/Linux) or `build/pack.ps1` (Windows) packs
  and verifies the four NuGet packages into `artifacts/`; verification installs
  Basalt.Templates, so use `--skip-test`/`-SkipTest` unless asked.
- Toolchain: `build/setup-dev.ps1 -Check` / `build/setup-dev.sh --check` lists
  what is present or missing without installing anything.
- Language server: `dotnet publish src/Basalt.Razor.Vb.LanguageServer -c Release
  -r <rid> --self-contained -o extensions/<extension>/server`.
- VS Code: `npm ci && npm run compile` in `extensions/vscode-vbrazor` (Node 18+).
  Rider: `./gradlew buildPlugin` in `extensions/rider-vbrazor` (JDK 21).
  Visual Studio: needs the "Visual Studio extension development" workload.
- Choose checks from the change; instruction-only edits need reference checks,
  not the suite. The suite must stay green on Windows, macOS and Linux: guard
  Unix-only behaviour (PTY, `file`, clang cross-compiling) explicitly.
