---
name: delegate
description: Use when handing a bounded, independent piece of work to a subagent, to pick the agent or Codex model by difficulty and write the contract. Not for running one command or summarising output, which you do directly.
---

# Delegate

Route by difficulty with the agent table in CLAUDE.md: it names each agent, its model and effort for this repository. Always delegate by agent name so no delegate inherits an expensive owner. Usual Codex equivalents:

| Model in the CLAUDE.md table | Codex |
| --- | --- |
| Haiku 5.5 | luna |
| Sonnet 5.5 | terra |
| Opus 5.5, Fable 5.1 | astra |

Use `sol` only for a large package with a settled design. Codex model IDs: the live model list wins.

Rules:
- Write the contract with these fields: Outcome; Evidence (paths, never pasted content); Exclusive files; Constraints; Checks; Done when; Report.
- Constraints always include: no push; no commit or staging unless CLAUDE.md gives that agent the job; no checkout, restore, reset, stash or clean; no agent spawning.
- Report format: changed files, check results with counts, open issues; 150-250 words.
- Respect the delegate cap in CLAUDE.md; concurrent agents get disjoint files.
- Never delegate just to run a command or summarise its output.
- Non-trivial Haiku output goes through `code-reviewer` before you rely on it.
- If a task-mechanic reports that the task needs task-builder, re-route it. Do not retry the mechanic.
- Inspect the delegate's diff and evidence. Repeat a read or test only when it is stale or contradicted.

Contract template:

```text
Outcome: <observable result that ends the task>
Evidence: <paths and line ranges>
Exclusive files: <paths the delegate may change>
Constraints: no push; no commit or staging (unless this agent's job); no checkout, restore, reset, stash or clean; no agent spawning; <task-specific limits>
Checks: <exact commands>
Done when: <condition>
Report (150-250 words): changed files, check results with counts, open issues.
```
