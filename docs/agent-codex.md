# Codex adapter

Codex reads AGENTS.md and SKILLS.md; the `.claude/` agents and skills are
Claude Code only. Model IDs were checked on 2026-09-27: the live model list
wins, never invent an ID.

## Profiles

Each developer adds these to their own `~/.codex/config.toml` (personal
configuration, never committed), then picks one per session or task with
`codex --profile <name>`:

```toml
[profiles.luna]   # scouting, changes with a spec and a pattern to copy
model = "gpt-6-luna"
model_reasoning_effort = "medium"

[profiles.terra]  # default owner, changes needing judgment, ordinary review
model = "gpt-5.6-terra"
model_reasoning_effort = "high"

[profiles.sol]    # only a large implementation package with a settled design
model = "gpt-6-sol"
model_reasoning_effort = "high"

[profiles.astra]  # only critical-invariant review or hard diagnosis
model = "gpt-6-astra"
model_reasoning_effort = "xhigh"
```

## Routing

Start on `terra`. Hand a bounded task to `luna` when the contract names a
reference example to copy; a `luna` result that is not trivial is reviewed on
`terra`, a critical-invariant diff on `astra`. Escalate one question with its
evidence, never the conversation (SKILLS.md, "Route by difficulty").

## Code quality

AGENTS.md "Code style" binds every Codex tier, `luna` most of all. Before
handing over, reread your own diff as a reviewer would and fix it until each
answer is yes:

1. Would a newcomer understand every name without reading its definition?
2. Does every function read as blank-line-separated steps, and has every
   step longer than ~15 lines become its own named function?
3. Is there one statement per line, with no packed expressions, nested
   ternaries or one-line call chains?
4. Does every comment explain why, in a full sentence, and none restate code?
5. Do braces, naming, `var`, member order and spacing match the surrounding
   file exactly, with no unrelated line reformatted?

A `terra` review of `luna` output rejects violations of these rules as
defects, not as taste.

## Context

Codex honours `.gitignore` and `.ignore` when searching with `rg`, but has no
equivalent of the Claude deny rules: never read `node_modules`, `bin`, `obj`,
`extensions/*/server`, `extensions/rider-vbrazor/.intellijPlatform`,
`extensions/rider-vbrazor/build` or `artifacts`. Start a new session when the
topic changes and keep the resume state in `docs/planning/`.
