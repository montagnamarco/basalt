---
name: mapping-roundtrip-test
description: "Use when changing a writer, a source mapping or the #ExternalSource emission in Basalt.Razor.Vb, to write or check the round-trip mapping test that proves positions survive generation. The diff then needs critical-reviewer."
---

# Mapping round-trip test

Invariant (AGENTS.md, critical): every VB fragment taken from a template carries a mapping and an `#ExternalSource` directive. An off-by-one does not crash. IntelliSense describes the neighbouring token and breakpoints bind to the wrong line.

Coordinates:
- Template mappings are one-based.
- LSP positions are zero-based lines and columns, in UTF-16 code units.
- Convert at one boundary only. Never convert again downstream.

Steps:
1. Find the nearest existing test: `rg -l "ExternalSource|SourceMapping" tests/Basalt.Tests`. Copy the closest one, for example `SourceMapTests.cs`, `ExternalSourceTests.cs` or `VbPageSourceMappingTests.cs`, instead of starting empty.
2. Use a template with a real token at a known position. Resolve that position in the template.
3. Map it to the generated code, then map the generated position back. Assert the exact line and column after the round trip, not merely that a mapping exists.
4. Assert that the `#ExternalSource` directive is emitted for the fragment and that its line matches the template line.
5. Add a negative case: a position in code the template did not write maps to nothing.
6. Reintroduce the defect once, for example shift one column in the writer. Run the test and confirm it fails on the expected assertion. Undo the edit by hand, rerun, and confirm it passes.
7. Run the narrowed suite: `dotnet test tests/Basalt.Tests --filter "FullyQualifiedName~ClassName"`, with the class you copied.
8. Send the diff to `critical-reviewer` with the invariant name, the test log path and its counts. Do not send your reasoning.
