# Claude entry point

@AGENTS.md
@SKILLS.md

AGENTS.md holds this repository's boundaries and critical invariants; SKILLS.md
the shared workflow. Load the references listed in AGENTS.md only when needed.

## Claude Code routing

The host fixes the session model at start; this file cannot change it. Prefer
`claude-sonnet-5-5` as owner of new sessions and choose `claude-opus-5-5` only
for a session dominated by design or hard diagnosis. An Opus owner still hands
routine implementation to `task-builder`. One topic per session: every turn
resends the whole conversation, so start a new session (or `/clear`) when the
topic changes. Route delegated work by difficulty:

| Work | Agent | Model | Effort |
| --- | --- | --- | --- |
| Locate evidence, bounded reading, inventories, saved-log triage | `task-scout` | `claude-haiku-5-5` | low |
| Change with a written spec and an example or obvious pattern (simple logic, l10n, renames, docs, codegen, tests), exclusive files | `task-mechanic` | `claude-haiku-5-5` | high |
| Change needing design judgment, concurrency or threading, or next to a critical invariant, exclusive files | `task-builder` | `claude-sonnet-5-5` | high |
| Independent review of an ordinary non-trivial diff | `code-reviewer` | `claude-sonnet-5-5` | high |
| Independent review of a critical diff; hard bounded diagnosis | `critical-reviewer` | `claude-opus-5-5` | xhigh |
| One high-consequence question critical-reviewer left open | `frontier-reasoner` | `claude-fable-5-1` | high |

Haiku is the default implementer: its quality is held by a written contract
with a reference example and by the mandatory Sonnet or Opus review below, not
by a stronger model. A mechanic that reports "needs task-builder" is re-routed,
not retried.

Keep Haiku contexts under 100k tokens: above that its price rises fivefold.

Procedures load on demand from `.claude/skills/` (`delegate`, `review-handoff`,
`checks`, `mapping-roundtrip-test`, `package-and-server`, `session-hygiene`);
only their descriptions cost context until used. `.claude/settings.json` denies
reads of dependency and build output, and a hook blocks shell reads of it.

Model, effort and turn limits are pinned in `.claude/agents/`: always delegate
by agent name so no delegate inherits an expensive owner. The agents start
without CLAUDE.md and read at most AGENTS.md, so the contract must name the
files, invariants and checks.
Use exact IDs; if one does not resolve, disclose the fallback once.

## Escalation ladder

1. Direct tool first: known search, build, test or formatter needs no agent.
2. Cheapest adequate tier; raise effort before changing model.
3. Escalate one bounded question with its evidence, never the conversation.
   Tell the user why before involving Opus. `frontier-reasoner` only after a
   `critical-reviewer` attempt left the same question open.
4. Return implementation and verification to Sonnet, Haiku or direct tools.

## Independent review (mandatory)

- Diff touching a critical invariant in AGENTS.md: `critical-reviewer`.
- Other non-trivial diff (logic change, several files, public contract):
  `code-reviewer`.
- Trivial diff (text, formatting, comments, obvious one-liner): none.

Save the final diff where Git never commits it, `git diff > .git/review-<topic>.diff`
(outside Git, list the changed files), and pass its path with the invariants
and test evidence, never the author's reasoning. Fix the findings, then
re-review only the changed hunks. Self-review is never independent review.

## Delegation contract

At most six active delegates, on disjoint files. Pass outcome, evidence
locations, exclusive files, constraints, checks and done condition. Delegates
never commit, push or spawn agents. Keep with the owner (never the pinned
builder) changes to a critical invariant or to the shared spine named in
AGENTS.md, and any change whose contract would take longer than the change.
Never spawn an agent to run a command or summarize its output. Use fresh-context
subagents, not forks; built-in Explore/Plan agents know no project rules.
