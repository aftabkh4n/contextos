# Forget and Supersede Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let the agent retire an outdated memory (`forget`) or replace it in one call (`remember` with `supersedes`).

**Architecture:** Both features archive through the existing `IMemoryStore.ArchiveManyAsync`. Recall, hydration and `context` already skip archived rows, so no change there. One shared check, `ForgetTool.LoadActiveAsync`, validates an id before anything changes.

**Tech Stack:** .NET 10, ModelContextProtocol C# SDK, SQLite, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-17-forget-memory-design.md`

## Global Constraints

- Archive, never delete. No schema change, no migration.
- Validation errors throw `ArgumentException` (the SDK turns them into `isError` results with the message). Runtime failures are logged and rethrown as `InvalidOperationException` with no internal detail, matching `RememberTool`.
- Never log memory content or `reason` text. Log only id, length and the 8-char SHA-256 fingerprint (`RememberTool.ContentFingerprint`).
- Every tool description is 80 characters or more, and every parameter description is 10 or more (`ToolsList_EveryToolAndParameterIsDescribed`).
- Docs: plain English, no em dashes, no buzzwords (CLAUDE.md).
- Build has warnings as errors. Use `dotnet build` and `dotnet test` from the repo root. If MSB3027 file locks appear, follow "File lock workaround" in CLAUDE.md.

## Review Focus

1. Id from another workspace: `GetMemoryByIdAsync` is not workspace-scoped, so the check must compare `Memory.WorkspaceId` to `ws.WorkspaceId`. Expect an error. (Task 1 test.)
2. Forget the same id twice: the second call errors and says the memory is already archived. (Task 1 test.)
3. Empty or whitespace id: an error, not a store lookup. (Task 1 test, Task 2 test.)
4. `supersedes` pointing at an archived or unknown memory: nothing is stored. (Task 2 test.)
5. Store fails after the new memory is saved but before the old one is archived: the new memory stays, the error is logged with both ids, and the caller gets a clean `InvalidOperationException`. No transaction; the agent can call `forget` again. (Task 2 test with a store whose `ArchiveManyAsync` throws.)

---

### Task 1: `forget` tool

**Files:**
- Create: `src/ContextOS.Mcp/Tools/ForgetTool.cs`
- Modify: `src/ContextOS.Mcp/Program.cs:217-220` (add `.WithTools<ForgetTool>()`)
- Modify: `src/ContextOS.Mcp/Tools/RememberTool.cs` (make `ContentFingerprint` `internal static` so `ForgetTool` reuses it)
- Create: `tests/ContextOS.Tests/ForgetTests.cs`
- Modify: `tests/ContextOS.Tests/McpIntegrationTests.cs` (tool count 4 to 5; `ToolsList_ContainsRememberAndRecall` also asserts `forget`)

**Interfaces:**
- Produces:
  - `public sealed class ForgetTool(IMemoryStore store, WorkspaceContext ws, ILogger<ForgetTool> logger)`
  - `[McpServerTool(Name = "forget")] public Task<string> ForgetAsync(string id, string? reason = null, CancellationToken ct = default)` returns JSON `{id, message}`, message `"Forgot: <first 60 chars>..."` (same preview rule as `remember`).
  - `internal static Task<Memory> LoadActiveAsync(IMemoryStore store, string workspaceId, string id, CancellationToken ct)` throws `ArgumentException` when id is blank, not found, in another workspace, or `ArchivedAt` is set. Task 2 uses it.
- Description text (tool): `"Archives a memory that is wrong or outdated so recall, context and session start stop showing it. Get the id from recall. The row is kept in the local database, not deleted. To replace a fact, prefer remember with supersedes. Returns JSON {id, message}."`
- Parameter descriptions: `id`: `"Memory id, as returned by recall"`; `reason`: `"Optional note on why, written to the log as length and hash only"`.

- [ ] **Step 1: Write failing tests in `ForgetTests.cs`**

Fixture like `SkillTests`: `SqliteStore.OpenAsync(":memory:")`, workspace `"ws-forget"`, `WorkspaceContext("ws-forget", "/test/forget")`.

```csharp
[Fact] Forget_ArchivesMemory_AndContextNoLongerShowsIt
//   add decision "rate limit is 100 per minute"; ForgetAsync(id)
//   Assert.NotNull((await _store.GetMemoryByIdAsync(id))!.ArchivedAt)
//   string blob = await HydrationBuilder.BuildAsync(_store, Ws, "forget-ws", null);
//   Assert.DoesNotContain("100 per minute", blob)
//   result JSON "id" == id
[Fact] Forget_UnknownId_ThrowsArgumentException
[Fact] Forget_BlankId_ThrowsArgumentException          // "" and "  "
[Fact] Forget_AlreadyArchived_ThrowsArgumentException  // second call; message contains "already archived"
[Fact] Forget_OtherWorkspace_ThrowsArgumentException   // memory added under "ws-other"; row stays active
[Fact] Forget_StoreThrows_WrapsInCleanException        // add a private store whose ArchiveManyAsync throws; message has no "Simulated"
```

Recall check, in a second class `ForgetRetrievalTests` set up like `SkillRetrievalTests` (ONNX + `HybridSearch`):

```csharp
[Fact] Recall_SkipsForgottenMemory
//   add note "deploy target is staging-eu"; forget it
//   results = await _search.SearchAsync(Ws, "deploy target", k: 5)
//   Assert.DoesNotContain(results, r => r.Id == id)
```

- [ ] **Step 2: Run tests, expect compile failure**

Run: `dotnet test --filter "FullyQualifiedName~Forget"`
Expected: build error, `ForgetTool` not found.

- [ ] **Step 3: Implement `ForgetTool` and register it**

Mirror `RememberTool`'s shape: validate (via `LoadActiveAsync`, outside the try), then `try { ArchiveManyAsync([id]); log } catch (Exception) { log error; throw InvalidOperationException("Failed to forget memory. Check the server logs for details.") }`. Log line: `forget: id={Id} reasonLength={Len} reasonHash={Hash} elapsed={Ms}ms` (length 0 and no hash when reason is null).

- [ ] **Step 4: Update `McpIntegrationTests`** (count to 5, assert `forget` in names).

- [ ] **Step 5: Run all tests**

Run: `dotnet build && dotnet test`
Expected: 0 warnings, all pass.

- [ ] **Step 6: Commit**

```bash
git add src/ContextOS.Mcp tests/ContextOS.Tests
git commit -m "feat: add forget tool to archive outdated memories"
```
Body: agents kept recalling facts that had changed, and no tool could retire one.

---

### Task 2: `supersedes` on `remember`, plus docs

**Files:**
- Modify: `src/ContextOS.Mcp/Tools/RememberTool.cs`
- Modify: `tests/ContextOS.Tests/ForgetTests.cs`
- Modify: `README.md` (tool list under "How it works": five tools, add `remember_skill` and `forget`; one line in "First five minutes" on replacing a fact)
- Modify: `CHANGELOG.md` (Unreleased, "Added")
- Modify: `DECISIONS.md` (one row, newest first)

**Interfaces:**
- Consumes: `ForgetTool.LoadActiveAsync(IMemoryStore, string, string, CancellationToken)` from Task 1.
- Produces: `RememberAsync(string content, string type = "note", string? tags = null, double importance = 0.5, string? supersedes = null, CancellationToken ct = default)`. Result JSON stays `{id, message}`. When `supersedes` is set, the message ends with ` (replaces <old id>)`.
- Parameter description for `supersedes`: `"Id of an older memory this one replaces. The older one is archived. Use when a fact changed."`
- Tool description gains: `"Pass supersedes to replace an outdated memory."` (keep the rest).

- [ ] **Step 1: Write failing tests in `ForgetTests.cs`**

```csharp
[Fact] Remember_WithSupersedes_StoresNewAndArchivesOld
//   old = "rate limit is 100 per minute"; remember "rate limit is 200 per minute", supersedes: old.Id
//   old.ArchivedAt != null; new row active; blob contains "200", not "100 per minute"
[Fact] Remember_SupersedesUnknownId_StoresNothing
//   ThrowsAsync<ArgumentException>; ListMemoriesAsync(Ws) count unchanged
[Fact] Remember_SupersedesArchivedId_StoresNothing
[Fact] Remember_ArchiveFailsAfterStore_KeepsNewMemoryAndThrowsClean
//   store wrapper: real SqliteStore for all calls except ArchiveManyAsync, which throws
//   ThrowsAsync<InvalidOperationException>; new memory is in ListMemoriesAsync
```

Existing callers that pass `ct` positionally must still compile. Check with `grep -rn "RememberAsync(" src tests`.

- [ ] **Step 2: Run tests, expect failure**

Run: `dotnet test --filter "FullyQualifiedName~Remember_"`
Expected: build error, no `supersedes` parameter.

- [ ] **Step 3: Implement**

When `supersedes` is not null, call `LoadActiveAsync` with the other validation, before the try. Inside the try: add, then `ArchiveManyAsync([supersedes])`. The existing catch logs; add `supersedes` to that error log line.

- [ ] **Step 4: Docs**

- CHANGELOG Unreleased, Added: `forget` tool and `supersedes` on `remember`, one or two sentences each; tools/list grows (measure bytes before and after with the integration test response, state the number).
- DECISIONS row 2026-12-17: forget archives instead of deleting, so a mistaken forget can be undone by hand; V4 repair migration stays correct because it runs once, before `forget` exists for that database.

- [ ] **Step 5: Run all tests**

Run: `dotnet build && dotnet test`
Expected: 0 warnings, all pass.

- [ ] **Step 6: Commit**

```bash
git add src tests README.md CHANGELOG.md DECISIONS.md
git commit -m "feat: let remember replace an outdated memory with supersedes"
```
Body: one call corrects a changed fact, instead of forget plus remember.
