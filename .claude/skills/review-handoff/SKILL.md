---
name: review-handoff
description: Use when a non-trivial diff is ready for independent review before commit, to pick the reviewer, save the diff and write the review prompt. Skip trivial text or formatting changes, which need no reviewer.
---

# Review handoff

1. Classify the diff against the critical invariants in AGENTS.md:
   - touches one: `critical-reviewer` (Opus, read-only).
   - other logic, several files or a public contract: `code-reviewer` (Sonnet, read-only).
   - text, formatting, comments or an obvious one-liner: no reviewer; say so.
2. Save the diff where Git never commits it:
   `git diff > .git/review-<topic>.diff`. Outside Git, list the changed files instead.
3. Collect the evidence: the test commands run, their exit codes and counts, and the invariants the diff touches.
4. Write the prompt from the template below. Pass paths and evidence only. Never pass the author's reasoning, pasted diff text or file contents.
5. Fix every finding. Then re-review only the changed hunks, listing the previous findings the reviewer must close.
6. Use `frontier-reasoner` only when `critical-reviewer` left exactly one question open, with its evidence. Tell the user why before using it.
7. A self-review is never independent review. If no reviewer runs, record the gap.

Prompt template:

```text
Read-only review. Diff: .git/review-<topic>.diff (base revision: <rev>).
Changed files: <paths>.
Invariants touched: <AGENTS.md invariant names, or none>.
Evidence: `<command>` -> exit <code>, <N> passed, <N> failed; `<command>` -> <result>.
Judge the code, not the explanation. Report defects with file:line, consequence
and proof, most severe first. State what you examined and what stays unverified.
```
