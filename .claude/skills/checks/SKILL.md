---
name: checks
description: Use when choosing how to verify a change, to pick the smallest command that proves the behaviour and to record its outcome compactly. Covers the .NET suites, the web tests, the VS Code and Rider builds, and instruction-only edits.
---

# Checks

Pick the smallest check that proves the behaviour, then the affected regressions. Run the full suite only for shared changes, release gates or on request.

| Change | Smallest check |
| --- | --- |
| One area of the .NET suite | `dotnet test tests/Basalt.Tests --filter "FullyQualifiedName~ClassName"` |
| HTTP integration | `dotnet test tests/Basalt.Web.Tests` |
| C# compile | `dotnet build Basalt.slnx` |
| VS Code extension | `cd extensions/vscode-vbrazor && npm ci && npm run compile` (Node 18+) |
| Rider plugin | `cd extensions/rider-vbrazor && ./gradlew buildPlugin` (JDK 21) |
| Instruction-only edit (md) | Reference checks only: every path and command cited exists |

Token-lean output:
- Build quietly: `dotnet build Basalt.slnx -v q -clp:ErrorsOnly`.
- Test quietly: `dotnet test tests/Basalt.Tests --filter "FullyQualifiedName~ClassName" --logger "console;verbosity=minimal"`.
- Redirect long output to a file under `.git/` or the scratchpad, for example `> .git/test-<topic>.log 2>&1`. Report only the counts, the errors and the log path.
- Do not read build output or dependency folders; read the log's summary lines.

Record every run: command, revision, environment (OS, SDK), exit code, counts and log path. A failing test, a dependency change or a new commit touching the shared parser or mapping table invalidates earlier evidence.

Cross-platform: the suite must pass on Windows, macOS and Linux. Guard Unix-only behaviour (PTY, `file`, clang cross-compiling) explicitly. Debugger tests are skipped unless netcoredbg is found (`BASALT_NETCOREDBG`, `~/.basalt/debugger/<rid>/`, PATH). Report a skip as a skip, never as a pass.
