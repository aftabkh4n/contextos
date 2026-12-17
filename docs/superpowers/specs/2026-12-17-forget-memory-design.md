# Forget and supersede memories

Status: approved 2026-12-17. Size: small change.

## Why

When a fact changes ("rate limit is 100/min", later "it is now 200"), the
agent keeps recalling the old value. ContextOS has no tool to correct or
remove a memory, so a wrong fact comes back in every session. 2026
comparisons of memory MCP servers name this as the failure users feel most.

## Goals

- Let the agent retire a memory that is wrong or outdated.
- Let the agent replace a memory with a corrected one in one call.

## Non-goals

- Showing the history of old values with dates.
- Restoring a forgotten memory through MCP (`unforget`). Add it if users ask.
- Adding memory ids to the hydration blob.

## Approaches

| Approach | Trade-off | Outcome |
|---|---|---|
| Archive (set `archived_at`), keep the row | Recoverable by hand; reuses existing column and filters; no migration | Picked |
| Hard delete (`DeleteMemoryAsync`) | Simplest, but a mistaken forget is permanent | Rejected |
| Old values kept visible with dates (Graphiti style) | Needs schema and recall output changes, and costs tokens on every result | Rejected, more than the problem needs |

## Design

- New MCP tool `forget(id, reason?)`. It archives one memory in the current
  workspace and returns `{id, message}`. An unknown id, an id from another
  workspace, or an id that is already archived returns a structured error.
  `reason` is logged only as length and hash, like `remember` content.
- `remember` gains an optional `supersedes` id. The id is checked first
  (exists, same workspace, not archived). A bad id fails before anything is
  stored. Then the new memory is stored and the old one archived.
- The agent gets ids from `recall`. Hydration stays id-free to keep its
  1000-byte cap.
- Tool descriptions tell the agent to use `remember` with `supersedes` when
  a fact changes.
- Recall, hydration and `context` already skip archived rows. No change there.

## Constraints

- The V4 repair migration assumes no tool archives memories. That still
  holds for any database V4 runs on, because V4 runs once, before `forget`
  exists for that database. Record this in DECISIONS.md.

## Tests

- A forgotten memory no longer appears in recall or hydration.
- `forget` with an unknown or already archived id returns an error.
- `remember` with `supersedes` stores the new memory and archives the old one.
- `remember` with a bad `supersedes` id stores nothing.

## Left to the builder

- Where the shared "load active memory in this workspace" check lives.
- Exact error wording.
