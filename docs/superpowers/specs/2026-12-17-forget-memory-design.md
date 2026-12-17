# Forget and supersede memories

Status: approved 2026-12-17, revised the same day (transactional supersede,
archive_reason column). Size: small change.

## Why

When a fact changes ("rate limit is 100/min", later "it is now 200"), the
agent keeps recalling the old value. ContextOS has no tool to correct or
remove a memory, so a wrong fact comes back in every session. 2026
comparisons of memory MCP servers name this as the failure users feel most.

## Goals

- Let the agent retire a memory that is wrong or outdated.
- Let the agent replace a memory with a corrected one in one call, all or
  nothing.
- Record why each memory was archived, so later repair migrations can tell
  decay from a deliberate decision.

## Non-goals

- Showing the history of old values with dates.
- Restoring a forgotten memory through MCP (`unforget`). Add it if users ask.
- Adding memory ids to the hydration blob.
- Backfilling a reason for rows archived before this change.

## Approaches

| Approach | Trade-off | Outcome |
|---|---|---|
| Archive (set `archived_at`), keep the row | Recoverable by hand; reuses existing filters | Picked |
| Hard delete (`DeleteMemoryAsync`) | Simplest, but a mistaken forget is permanent | Rejected |
| Old values kept visible with dates (Graphiti style) | Needs recall output changes and costs tokens on every result | Rejected, more than the problem needs |

## Design

### archive_reason column

- New migration at `user_version` 6 (slot 5 is the existing decay repair,
  called "V4 repair" in DECISIONS.md): `ALTER TABLE memories ADD COLUMN
  archive_reason TEXT`. Nullable. Existing archived rows stay NULL.
- Values: `decayed`, `forgotten`, `superseded`, as constants in Core.
- Decay sets `decayed` from now on. `forget` sets `forgotten`. `supersedes`
  sets `superseded`.
- `Memory` exposes `ArchiveReason`.
- DECISIONS.md: any future repair or un-archive migration must skip rows
  where `archive_reason` is `forgotten` or `superseded`.

### forget

- New MCP tool `forget(id, reason?)`. It archives one memory in the current
  workspace with reason `forgotten` and returns `{id, message}`. An unknown
  id, an id from another workspace, or an id that is already archived returns
  a structured error. The free-text `reason` is logged only as length and
  hash, like `remember` content. It is not stored.

### supersedes

- `remember` gains an optional `supersedes` id. The id is checked first
  (exists, same workspace, not archived), so a bad id fails before any work.
- The insert of the new memory and the archive of the old one (reason
  `superseded`) run in one SQLite transaction. The archive updates the old
  row only if it is still active in this workspace. If that matches no row,
  or anything else fails, the transaction rolls back: no new memory, old one
  still active, and the agent gets a clear error.
- The embedding is computed before the transaction starts.

### Unchanged

- Recall, hydration and `context` already skip archived rows.
- The agent gets ids from `recall`. Hydration stays id-free to keep its
  1000-byte cap.
- Tool descriptions tell the agent to use `remember` with `supersedes` when a
  fact changes.

## Tests

- Migration adds `archive_reason`; rows archived before it stay NULL.
- Decay archives with reason `decayed`.
- A forgotten memory has reason `forgotten` and no longer appears in recall
  or hydration.
- `forget` with an unknown, blank, other-workspace or already archived id
  returns an error.
- `remember` with `supersedes` stores the new memory and archives the old
  one with reason `superseded`.
- `remember` with a bad `supersedes` id stores nothing.
- If the archive step fails inside the transaction, neither change is kept.

## Left to the builder

- Exact error wording.
