# Forget and Supersede Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let the agent retire an outdated memory (`forget`) or replace it atomically (`remember` with `supersedes`), and record why every memory was archived.

**Architecture:** A nullable `archive_reason` column (migration at `user_version` 6) records `decayed`, `forgotten` or `superseded`. `forget` archives through `ArchiveManyAsync`. Supersede uses a new store method that inserts and archives in one SQLite transaction. Recall, hydration and `context` already skip archived rows.

**Tech Stack:** .NET 10, ModelContextProtocol C# SDK, Microsoft.Data.Sqlite, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-17-forget-memory-design.md`

## Global Constraints

- Archive, never delete.
- Migration goes to `user_version` 6. Slot 5 is the existing decay repair. Rows archived before the migration keep `archive_reason` NULL.
- Reason values exactly: `decayed`, `forgotten`, `superseded`.
- Validation errors throw `ArgumentException`. Runtime failures are logged and rethrown as `InvalidOperationException` with no internal detail, matching `RememberTool`.
- Never log memory content or `reason` text. Log only ids, lengths and the 8-char SHA-256 fingerprint (`RememberTool.ContentFingerprint`).
- Tool descriptions 80+ chars, parameter descriptions 10+ (`ToolsList_EveryToolAndParameterIsDescribed`).
- Docs: plain English, no em dashes, no buzzwords (CLAUDE.md).
- Warnings are errors. Run `dotnet build` and `dotnet test` from the repo root. On MSB3027 locks, see "File lock workaround" in CLAUDE.md.

## Review Focus

1. Id from another workspace: `GetMemoryByIdAsync` is not workspace-scoped, so the check compares `Memory.WorkspaceId` to `ws.WorkspaceId`. (Task 2 test.)
2. Forget the same id twice: second call errors with "already archived". (Task 2 test.)
3. Empty or whitespace id: an error, no store lookup. (Task 2, Task 3 tests.)
4. Old memory archived between the pre-check and the transaction (two agents racing): the conditional UPDATE matches 0 rows, the transaction rolls back, nothing new is stored. (Task 3 test: call `ReplaceMemoryAsync` directly with an already archived id.)
5. Failure inside the transaction after the INSERT: both changes roll back, FTS triggers included. (Task 3 test with a SQLite trigger that aborts the archive UPDATE.)

---

### Task 1: `archive_reason` column and decay reason

**Files:**
- Modify: `src/ContextOS.Core/Memory.cs` (add `string? ArchiveReason = null` as the last record parameter)
- Create: `src/ContextOS.Core/ArchiveReasons.cs` (`public static class ArchiveReasons { Decayed = "decayed", Forgotten = "forgotten", Superseded = "superseded" }`, like `MemoryTypes`)
- Modify: `src/ContextOS.Core/IMemoryStore.cs:45-46`
- Modify: `src/ContextOS.Storage/Migrations.cs` (header line `6 — archive_reason column`; new `internal static readonly string[] V6ArchiveReason = ["ALTER TABLE memories ADD COLUMN archive_reason TEXT"]`)
- Modify: `src/ContextOS.Storage/SqliteStore.cs` (`MigrateAsync`: `if (version < 6) await ApplyAsync(Migrations.V6ArchiveReason, 6, ct);`; select `archive_reason` in the three memory SELECTs and `ReadMemory`; `ArchiveManyAsync` sets it)
- Modify: `src/ContextOS.Storage/DecayService.cs:61` (pass `ArchiveReasons.Decayed`)
- Modify: `tests/ContextOS.Tests/ToolErrorHandlingTests.cs:145` (fake store signature)
- Test: `tests/ContextOS.Tests/UpgradeMigrationTests.cs`, `tests/ContextOS.Tests/DecayTests.cs`

**Interfaces:**
- Produces:
  - `Task ArchiveManyAsync(IReadOnlyList<string> ids, string reason, CancellationToken ct = default)`; SQL `UPDATE memories SET archived_at = @now, archive_reason = @reason WHERE id IN (...)`.
  - `Memory.ArchiveReason` (string?).
  - `ArchiveReasons.Decayed / Forgotten / Superseded`.
- `HybridSearch.cs:332` builds `Memory` positionally; it compiles unchanged because the new parameter has a default.

- [ ] **Step 1: Write failing tests**

```csharp
// UpgradeMigrationTests
[Fact] Upgrade_FromVersion5_AddsArchiveReason_LeavesOldArchivedRowsNull
//   build DB at user_version 5 (same helper style as the version 3 and 4 tests) with one archived row
//   OpenAsync; PRAGMA user_version == 6; GetMemoryByIdAsync(row).ArchiveReason == null; ArchivedAt still set

// DecayTests
[Fact] Decay_SetsArchiveReasonDecayed
//   existing expired-memory setup; after the pass, ArchiveReason == "decayed"
```

- [ ] **Step 2: Run, expect failure**

Run: `dotnet test --filter "FullyQualifiedName~Upgrade_FromVersion5|FullyQualifiedName~Decay_SetsArchiveReason"`
Expected: compile error, `ArchiveReason` not defined.

- [ ] **Step 3: Implement as listed under Files.**

- [ ] **Step 4: Run all tests**

Run: `dotnet build && dotnet test`
Expected: 0 warnings, all pass (existing migration tests still see version 5 behavior before 6).

- [ ] **Step 5: Commit**

```bash
git commit -m "feat(storage): record why a memory was archived"
```
Body: so later repair migrations can tell decay from a deliberate forget or replace.

---

### Task 2: `forget` tool

**Files:**
- Create: `src/ContextOS.Mcp/Tools/ForgetTool.cs`
- Modify: `src/ContextOS.Mcp/Program.cs:217-220` (`.WithTools<ForgetTool>()`)
- Modify: `src/ContextOS.Mcp/Tools/RememberTool.cs` (make `ContentFingerprint` `internal static`)
- Create: `tests/ContextOS.Tests/ForgetTests.cs`
- Modify: `tests/ContextOS.Tests/McpIntegrationTests.cs` (tool count 4 to 5; `ToolsList_ContainsRememberAndRecall` also asserts `forget`)

**Interfaces:**
- Consumes: `ArchiveManyAsync(ids, reason, ct)`, `ArchiveReasons.Forgotten` (Task 1).
- Produces:
  - `public sealed class ForgetTool(IMemoryStore store, WorkspaceContext ws, ILogger<ForgetTool> logger)`
  - `[McpServerTool(Name = "forget")] public Task<string> ForgetAsync(string id, string? reason = null, CancellationToken ct = default)` returns JSON `{id, message}`, message `"Forgot: <first 60 chars>..."` (same preview rule as `remember`).
  - `internal static Task<Memory> LoadActiveAsync(IMemoryStore store, string workspaceId, string id, CancellationToken ct)` throws `ArgumentException` when id is blank, not found, in another workspace, or archived. Task 3 uses it.
- Tool description: `"Archives a memory that is wrong or outdated so recall, context and session start stop showing it. Get the id from recall. The row is kept in the local database, not deleted. To replace a fact, prefer remember with supersedes. Returns JSON {id, message}."`
- Parameters: `id`: `"Memory id, as returned by recall"`; `reason`: `"Optional note on why, written to the log as length and hash only"`.

- [ ] **Step 1: Write failing tests in `ForgetTests.cs`**

Fixture like `SkillTests`: `SqliteStore.OpenAsync(":memory:")`, workspace `"ws-forget"`, `WorkspaceContext("ws-forget", "/test/forget")`.

```csharp
[Fact] Forget_ArchivesWithReasonForgotten_AndHydrationOmitsIt
//   add decision "rate limit is 100 per minute"; ForgetAsync(id)
//   row.ArchivedAt != null; row.ArchiveReason == "forgotten"
//   blob = await HydrationBuilder.BuildAsync(_store, Ws, "forget-ws", null); DoesNotContain("100 per minute")
[Fact] Forget_UnknownId_ThrowsArgumentException
[Fact] Forget_BlankId_ThrowsArgumentException          // "" and "  "
[Fact] Forget_AlreadyArchived_ThrowsArgumentException  // message contains "already archived"
[Fact] Forget_OtherWorkspace_ThrowsArgumentException   // memory under "ws-other" stays active
[Fact] Forget_StoreThrows_WrapsInCleanException        // ThrowingMemoryStore-style fake; no "Simulated" in message
```

Second class `ForgetRetrievalTests`, set up like `SkillRetrievalTests` (ONNX + `HybridSearch`):

```csharp
[Fact] Recall_SkipsForgottenMemory
//   add note "deploy target is staging-eu"; forget it
//   SearchAsync(Ws, "deploy target", k: 5) does not contain its id
```

- [ ] **Step 2: Run, expect failure**

Run: `dotnet test --filter "FullyQualifiedName~Forget"`
Expected: compile error, `ForgetTool` not found.

- [ ] **Step 3: Implement `ForgetTool` and register it**

Shape of `RememberTool`: `LoadActiveAsync` outside the try (validation passes through), then archive in a try; catch logs and throws `InvalidOperationException("Failed to forget memory. Check the server logs for details.")`. Log line: `forget: id={Id} reasonLength={Len} reasonHash={Hash} elapsed={Ms}ms`.

- [ ] **Step 4: Run all tests**

Run: `dotnet build && dotnet test`
Expected: 0 warnings, all pass.

- [ ] **Step 5: Commit**

```bash
git commit -m "feat: add forget tool to archive outdated memories"
```
Body: agents kept recalling facts that had changed, and no tool could retire one.

---

### Task 3: transactional `supersedes` on `remember`, plus docs

**Files:**
- Modify: `src/ContextOS.Core/IMemoryStore.cs`, `src/ContextOS.Storage/SqliteStore.cs`, `tests/ContextOS.Tests/ToolErrorHandlingTests.cs` (fake store)
- Modify: `src/ContextOS.Mcp/Tools/RememberTool.cs`
- Modify: `tests/ContextOS.Tests/ForgetTests.cs`
- Modify: `README.md` (tool list under "How it works": five tools including `remember_skill` and `forget`; one line in "First five minutes" on replacing a fact)
- Modify: `CHANGELOG.md` (Unreleased, Added), `DECISIONS.md` (rows, newest first)

**Interfaces:**
- Consumes: `ForgetTool.LoadActiveAsync` (Task 2), `ArchiveReasons.Superseded` (Task 1).
- Produces:
  - `Task<Memory> ReplaceMemoryAsync(string oldId, string workspaceId, string type, string content, string? tags = null, double importance = 0.5, CancellationToken ct = default)` on `IMemoryStore` and `SqliteStore`. Computes the embedding first, then in one transaction: the same INSERT as `AddMemoryAsync` (extract a private helper that takes the transaction), then `UPDATE memories SET archived_at = @now, archive_reason = 'superseded' WHERE id = @oldId AND workspace_id = @ws AND archived_at IS NULL`. If that UPDATE affects 0 rows, roll back and throw `InvalidOperationException("Memory <oldId> is no longer active.")`. Any exception rolls back.
  - `RememberAsync(string content, string type = "note", string? tags = null, double importance = 0.5, string? supersedes = null, CancellationToken ct = default)`. Result stays `{id, message}`; with `supersedes`, message ends ` (replaces <old id>)`.
- `supersedes` description: `"Id of an older memory this one replaces. The older one is archived in the same step. Use when a fact changed."`
- Tool description gains: `"Pass supersedes to replace an outdated memory."`

- [ ] **Step 1: Write failing tests in `ForgetTests.cs`**

```csharp
[Fact] Remember_WithSupersedes_StoresNewAndArchivesOldAsSuperseded
//   old "rate limit is 100 per minute"; remember "rate limit is 200 per minute", supersedes: old.Id
//   old.ArchiveReason == "superseded"; new row active; hydration has "200", not "100 per minute"
[Fact] Remember_SupersedesUnknownId_StoresNothing        // ArgumentException; memory count unchanged
[Fact] Remember_SupersedesArchivedId_StoresNothing
[Fact] ReplaceMemory_OldIdAlreadyArchived_RollsBack
//   call _store.ReplaceMemoryAsync directly with an archived id (skips the tool pre-check)
//   ThrowsAsync<InvalidOperationException>; memory count unchanged
[Fact] Remember_ArchiveFailsInsideTransaction_KeepsNeither
//   on _store.Connection: CREATE TRIGGER fail_archive BEFORE UPDATE OF archived_at ON memories
//     BEGIN SELECT RAISE(ABORT, 'test'); END
//   remember with supersedes: ThrowsAsync<InvalidOperationException>, message has no "test"
//   memory count unchanged; old row ArchivedAt == null; FTS: SELECT count(*) FROM memories_fts WHERE memories_fts MATCH '200' == 0
```

- [ ] **Step 2: Run, expect failure**

Run: `dotnet test --filter "FullyQualifiedName~Remember_Supersedes|FullyQualifiedName~Remember_WithSupersedes|FullyQualifiedName~ReplaceMemory|FullyQualifiedName~Remember_ArchiveFails"`
Expected: compile error, no `supersedes` parameter.

- [ ] **Step 3: Implement**

`RememberTool`: when `supersedes` is not null, `LoadActiveAsync` runs with the other validation, before the try. Inside the try, call `ReplaceMemoryAsync` instead of `AddMemoryAsync`. The existing catch logs (add `supersedes` to the error log line) and throws the clean `InvalidOperationException`.

- [ ] **Step 4: Docs**

- CHANGELOG Unreleased, Added: `forget`, `supersedes` (atomic), and `archive_reason`. State the tools/list size before and after in bytes (measure from the `tools/list` response).
- DECISIONS rows dated 2026-12-17:
  - forget archives instead of deleting, so a mistaken forget can be undone by hand.
  - archive_reason lives at user_version 6, because slot 5 is the decay repair. Any future repair or un-archive migration must skip rows where archive_reason is 'forgotten' or 'superseded'.
  - supersede runs insert and archive in one transaction, so a failure never leaves two active versions of a fact or a lost one.

- [ ] **Step 5: Run all tests**

Run: `dotnet build && dotnet test`
Expected: 0 warnings, all pass.

- [ ] **Step 6: Commit**

```bash
git commit -m "feat: let remember replace an outdated memory with supersedes"
```
Body: one call corrects a changed fact, and the swap is all or nothing.
