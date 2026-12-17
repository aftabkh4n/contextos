namespace ContextOS.Core;

/// <summary>Persistence contract for memories and workspaces.</summary>
public interface IMemoryStore
{
    /// <summary>Inserts a new memory and returns it with its generated ID and timestamp.</summary>
    Task<Memory> AddMemoryAsync(
        string workspaceId,
        string type,
        string content,
        string? source = null,
        string? tags = null,
        double importance = 0.5,
        int decayDays = 90,
        CancellationToken ct = default);

    /// <summary>
    /// Inserts a new memory and archives <paramref name="oldId"/> as superseded in one
    /// transaction. Returns null and keeps neither change when the old memory is no longer
    /// active in <paramref name="workspaceId"/>. Other failures throw and keep neither change.
    /// </summary>
    Task<Memory?> ReplaceMemoryAsync(
        string oldId,
        string workspaceId,
        string type,
        string content,
        string? tags = null,
        double importance = 0.5,
        int decayDays = 90,
        CancellationToken ct = default);

    /// <summary>Returns the memory with <paramref name="id"/>, or null if not found.</summary>
    Task<Memory?> GetMemoryByIdAsync(string id, CancellationToken ct = default);

    /// <summary>Lists memories for a workspace, newest first, with optional filters.</summary>
    Task<IReadOnlyList<Memory>> ListMemoriesAsync(
        string workspaceId,
        MemoryFilter? filter = null,
        CancellationToken ct = default);

    /// <summary>Deletes the memory with <paramref name="id"/>. Returns true if a row was removed.</summary>
    Task<bool> DeleteMemoryAsync(string id, CancellationToken ct = default);

    /// <summary>Inserts or updates the workspace record.</summary>
    Task UpsertWorkspaceAsync(Workspace workspace, CancellationToken ct = default);

    /// <summary>Returns the workspace with <paramref name="id"/>, or null if not found.</summary>
    Task<Workspace?> GetWorkspaceAsync(string id, CancellationToken ct = default);

    /// <summary>Records a hydration event. Overwrites any existing row for the same session.</summary>
    Task LogHydrationAsync(
        string workspaceId,
        string sessionId,
        string contextHash,
        CancellationToken ct = default);

    /// <summary>Returns all non-archived memories across the store, regardless of workspace.</summary>
    Task<IReadOnlyList<Memory>> ListAllActiveMemoriesAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets <c>archived_at</c> to now and <c>archive_reason</c> to <paramref name="reason"/>
    /// for each memory ID in <paramref name="ids"/>. Use an <see cref="ArchiveReasons"/> value.
    /// </summary>
    Task ArchiveManyAsync(IReadOnlyList<string> ids, string reason, CancellationToken ct = default);
}
