---
name: package-and-server
description: Use when packing the Basalt NuGet packages or publishing the language server into an editor extension. Covers the pack scripts, the publish command, and the publishing actions that stay with the user.
---

# Package and language server

Toolchain first: `build/setup-dev.sh --check` (macOS/Linux) or `build/setup-dev.ps1 -Check` (Windows). It lists what is missing and installs nothing.

Packing:
- macOS/Linux: `build/pack.sh --skip-test`. Windows: `build/pack.ps1 -SkipTest`.
- Output goes to `artifacts/`: the four NuGet packages. Report their names and the result, not the folder listing.
- Omit the skip flag only when the user asks. Verification installs Basalt.Templates on this machine, which needs the user's approval.

Language server into an extension:
- `dotnet publish src/Basalt.Razor.Vb.LanguageServer -c Release -r <rid> --self-contained -o extensions/<extension>/server`
- Choose `<rid>` for the target platform. `<extension>` is `vscode-vbrazor`, `vs-vbrazor` or `rider-vbrazor`.
- Never read `extensions/<extension>/server`. It is generated output.

Never publish. These actions stay with the user:
- No `dotnet nuget push`, no `vsce publish`, no Visual Studio or JetBrains Marketplace upload, no GitHub release, no push.
- Propose the exact command in the reply and wait for explicit authorization. The root README shows a `dotnet nuget push` line: quote it as a proposal, never run it.
- Packing and publishing the server are local builds. Do not describe them as a release.
