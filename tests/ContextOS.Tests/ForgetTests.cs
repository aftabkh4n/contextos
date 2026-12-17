using System.Text.Json;
using ContextOS.Core;
using ContextOS.Embeddings;
using ContextOS.Mcp;
using ContextOS.Mcp.Tools;
using ContextOS.Retrieval;
using ContextOS.Storage;
using ModelContextProtocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContextOS.Tests;

// -------------------------------------------------------------------------
// Unit tests, no ONNX required
// -------------------------------------------------------------------------

public sealed class ForgetTests : IAsyncLifetime
{
    private SqliteStore _store = null!;

    private const string Ws = "ws-forget";

    public async Task InitializeAsync()
    {
        _store = await SqliteStore.OpenAsync(":memory:");
        await _store.UpsertWorkspaceAsync(
            new Workspace(Ws, "/test/forget", "forget-ws", null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    public async Task DisposeAsync() => await _store.DisposeAsync();

    private ForgetTool MakeForget() =>
        new(_store, new WorkspaceContext(Ws, "/test/forget"), NullLogger<ForgetTool>.Instance);

    private async Task FailArchivesAsync()
    {
        using var cmd = _store.Connection.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER fail_archive BEFORE UPDATE OF archived_at ON memories
            BEGIN SELECT RAISE(ABORT, 'Simulated archive failure'); END
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Forget_ArchivesWithReasonForgotten_AndHydrationOmitsIt()
    {
        Memory m = await _store.AddMemoryAsync(Ws, MemoryTypes.Decision, "rate limit is 100 per minute");

        string result = await MakeForget().ForgetAsync(m.Id, reason: "limit was raised");

        using JsonDocument doc = JsonDocument.Parse(result);
        Assert.Equal(m.Id, doc.RootElement.GetProperty("id").GetString());

        Memory? row = await _store.GetMemoryByIdAsync(m.Id);
        Assert.NotNull(row);
        Assert.NotNull(row.ArchivedAt);
        Assert.Equal(ArchiveReasons.Forgotten, row.ArchiveReason);

        string blob = await HydrationBuilder.BuildAsync(_store, Ws, "forget-ws", null);
        Assert.DoesNotContain("100 per minute", blob);
    }

    [Fact]
    public async Task Forget_UnknownId_ThrowsMcpException()
    {
        await Assert.ThrowsAsync<McpException>(() => MakeForget().ForgetAsync("01NOTAREALID"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Forget_BlankId_ThrowsMcpException(string id)
    {
        await Assert.ThrowsAsync<McpException>(() => MakeForget().ForgetAsync(id));
    }

    [Fact]
    public async Task Forget_AlreadyArchived_ThrowsMcpException()
    {
        Memory m = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "something");
        await MakeForget().ForgetAsync(m.Id);

        var ex = await Assert.ThrowsAsync<McpException>(() => MakeForget().ForgetAsync(m.Id));
        Assert.Contains("already archived", ex.Message);
    }

    [Fact]
    public async Task Forget_OtherWorkspace_ThrowsMcpException()
    {
        await _store.UpsertWorkspaceAsync(
            new Workspace("ws-other", "/test/other", "other", null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Memory other = await _store.AddMemoryAsync("ws-other", MemoryTypes.Note, "belongs elsewhere");

        await Assert.ThrowsAsync<McpException>(() => MakeForget().ForgetAsync(other.Id));

        Memory? row = await _store.GetMemoryByIdAsync(other.Id);
        Assert.NotNull(row);
        Assert.Null(row.ArchivedAt);
    }

    [Fact]
    public async Task Forget_StoreThrows_WrapsInCleanException()
    {
        Memory m = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "something");
        await FailArchivesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => MakeForget().ForgetAsync(m.Id));

        Assert.DoesNotContain("Simulated", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(ex.Message);
    }

    // -------------------------------------------------------------------------
    // remember with supersedes
    // -------------------------------------------------------------------------

    private RememberTool MakeRemember() =>
        new(_store, new WorkspaceContext(Ws, "/test/forget"), NullLogger<RememberTool>.Instance);

    private async Task<int> CountAllAsync() =>
        (await _store.ListMemoriesAsync(Ws, new MemoryFilter(IncludeArchived: true, Limit: 1000))).Count;

    [Fact]
    public async Task Remember_WithSupersedes_StoresNewAndArchivesOldAsSuperseded()
    {
        Memory old = await _store.AddMemoryAsync(Ws, MemoryTypes.Decision, "rate limit is 100 per minute");

        string result = await MakeRemember().RememberAsync(
            "rate limit is 200 per minute", MemoryTypes.Decision, supersedes: old.Id);

        using JsonDocument doc = JsonDocument.Parse(result);
        string newId = doc.RootElement.GetProperty("id").GetString()!;
        Assert.Contains($"(replaces {old.Id})", doc.RootElement.GetProperty("message").GetString());

        Memory? oldRow = await _store.GetMemoryByIdAsync(old.Id);
        Assert.Equal(ArchiveReasons.Superseded, oldRow!.ArchiveReason);
        Assert.NotNull(oldRow.ArchivedAt);
        Memory? newRow = await _store.GetMemoryByIdAsync(newId);
        Assert.Null(newRow!.ArchivedAt);

        string blob = await HydrationBuilder.BuildAsync(_store, Ws, "forget-ws", null);
        Assert.Contains("200 per minute", blob);
        Assert.DoesNotContain("100 per minute", blob);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Remember_BlankSupersedes_IsTreatedAsNone(string supersedes)
    {
        Memory other = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "unrelated fact");

        string result = await MakeRemember().RememberAsync("new fact", supersedes: supersedes);

        using JsonDocument doc = JsonDocument.Parse(result);
        Memory? created = await _store.GetMemoryByIdAsync(doc.RootElement.GetProperty("id").GetString()!);
        Assert.NotNull(created);
        Assert.Null(created.ArchivedAt);
        Assert.DoesNotContain("replaces", doc.RootElement.GetProperty("message").GetString());
        Assert.Null((await _store.GetMemoryByIdAsync(other.Id))!.ArchivedAt);
    }

    [Fact]
    public async Task Remember_SupersedesUnknownId_StoresNothing()
    {
        int before = await CountAllAsync();

        await Assert.ThrowsAsync<McpException>(() =>
            MakeRemember().RememberAsync("new fact", supersedes: "01NOTAREALID"));

        Assert.Equal(before, await CountAllAsync());
    }

    [Fact]
    public async Task Remember_SupersedesArchivedId_StoresNothing()
    {
        Memory old = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "old fact");
        await MakeForget().ForgetAsync(old.Id);
        int before = await CountAllAsync();

        await Assert.ThrowsAsync<McpException>(() =>
            MakeRemember().RememberAsync("new fact", supersedes: old.Id));

        Assert.Equal(before, await CountAllAsync());
    }

    [Fact]
    public async Task ReplaceMemory_OldIdAlreadyArchived_ReturnsNullAndRollsBack()
    {
        Memory old = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "old fact");
        await _store.ArchiveManyAsync([old.Id], ArchiveReasons.Forgotten);
        int before = await CountAllAsync();

        Memory? created = await _store.ReplaceMemoryAsync(old.Id, Ws, MemoryTypes.Note, "new fact");

        Assert.Null(created);
        Assert.Equal(before, await CountAllAsync());
    }

    [Fact]
    public async Task Remember_SupersedesSkill_KeepsNoDecay()
    {
        Memory old = await _store.AddMemoryAsync(Ws, MemoryTypes.Skill, "Skill: deploy v1", decayDays: 0);

        string result = await MakeRemember().RememberAsync(
            "Skill: deploy v2", MemoryTypes.Skill, supersedes: old.Id);

        using JsonDocument doc = JsonDocument.Parse(result);
        Memory? created = await _store.GetMemoryByIdAsync(doc.RootElement.GetProperty("id").GetString()!);
        Assert.Equal(0, created!.DecayDays);
    }

    [Fact]
    public async Task Remember_ArchiveFailsInsideTransaction_KeepsNeither()
    {
        Memory old = await _store.AddMemoryAsync(Ws, MemoryTypes.Decision, "rate limit is 100 per minute");
        await FailArchivesAsync();
        int before = await CountAllAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MakeRemember().RememberAsync("rate limit is 200 per minute", supersedes: old.Id));

        Assert.DoesNotContain("Simulated", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await CountAllAsync());
        Memory? oldRow = await _store.GetMemoryByIdAsync(old.Id);
        Assert.Null(oldRow!.ArchivedAt);

        using var cmd = _store.Connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM memories_fts WHERE memories_fts MATCH '200'";
        Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
    }
}

// -------------------------------------------------------------------------
// Retrieval test, needs the ONNX model
// -------------------------------------------------------------------------

public sealed class ForgetRetrievalTests : IAsyncLifetime
{
    private OnnxMiniLmProvider _provider = null!;
    private SqliteStore _store = null!;
    private HybridSearch _search = null!;

    private const string Ws = "ws-forget-retrieval";

    public async Task InitializeAsync()
    {
        _provider = OnnxMiniLmProvider.Create();
        _store = await SqliteStore.OpenAsync(":memory:", _provider);
        _search = new HybridSearch(_store.Connection, _provider);
        await _store.UpsertWorkspaceAsync(
            new Workspace(Ws, "/test/forget-retrieval", "ForgetRetrievalTests", null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        _provider.Dispose();
    }

    [Fact]
    public async Task Recall_SkipsForgottenMemory()
    {
        Memory m = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "deploy target is staging-eu");
        var tool = new ForgetTool(_store, new WorkspaceContext(Ws, "/test/forget-retrieval"),
            NullLogger<ForgetTool>.Instance);

        await tool.ForgetAsync(m.Id);

        IReadOnlyList<SearchResult> results = await _search.SearchAsync(Ws, "deploy target", k: 5);
        Assert.DoesNotContain(results, r => r.Id == m.Id);
    }
}
