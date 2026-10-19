---
name: session-hygiene
description: Use when a session gets long, changes topic, or reaches a milestone, to keep context lean, save the resume state and compact or clear correctly. Also covers how to read files and logs cheaply.
---

# Session hygiene

Topic:
- One topic per session. Run `/clear` when the topic changes, because every turn resends the whole conversation.
- Start from `git status`, the state file and the relevant paths, not from a tour of the repository.

Milestone, handoff or pause:
1. Update `docs/planning/<initiative>-state.md`. The folder is ignored by Git; never commit it. Keep 40-80 lines under these headings: active goal and completion criterion; detailed plan and current items; branch, last verified commit, changes in progress; decisions and invariants; files to read first; valid checks (command, revision, environment, result, artifact); open work (files, owner, next step); active resources; known limits.
2. Then run `/compact <what to keep>`, naming the state file path and the open items.

Reading:
- Batch independent reads in one turn.
- Use `rg` and line ranges (`Read` with offset and limit) instead of whole large files, such as `MainWindow.axaml.cs`, `CodeEditor.cs` or `DesignSurface.cs`.
- Never read build output or dependency folders: `node_modules`, `bin`, `obj`, `extensions/*/server`, `.intellijPlatform`, `artifacts`. `.claude/settings.json` denies them to Read and `.claude/hooks/guard-heavy-paths.sh` blocks shell reads; `.ignore` keeps lockfiles and minified vendor files out of searches.
- Never paste file contents into a prompt. Pass paths.
- Send full logs to a file under `.git/` or the scratchpad. Report counts, errors and the path.
- Never reread instructions already in context.

Resuming: compare the branch, the last commit and `git status` with the state file. The code wins over the file.
