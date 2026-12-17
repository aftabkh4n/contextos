using System.Text.Json;
using ContextOS.Core;
using ContextOS.Embeddings;
using ContextOS.Mcp;
using ContextOS.Mcp.Tools;
using ContextOS.Retrieval;
using ContextOS.Storage;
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
    public async Task Forget_UnknownId_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => MakeForget().ForgetAsync("01NOTAREALID"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Forget_BlankId_ThrowsArgumentException(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => MakeForget().ForgetAsync(id));
    }

    [Fact]
    public async Task Forget_AlreadyArchived_ThrowsArgumentException()
    {
        Memory m = await _store.AddMemoryAsync(Ws, MemoryTypes.Note, "something");
        await MakeForget().ForgetAsync(m.Id);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => MakeForget().ForgetAsync(m.Id));
        Assert.Contains("already archived", ex.Message);
    }

    [Fact]
    public async Task Forget_OtherWorkspace_ThrowsArgumentException()
    {
        await _store.UpsertWorkspaceAsync(
            new Workspace("ws-other", "/test/other", "other", null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Memory other = await _store.AddMemoryAsync("ws-other", MemoryTypes.Note, "belongs elsewhere");

        await Assert.ThrowsAsync<ArgumentException>(() => MakeForget().ForgetAsync(other.Id));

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
