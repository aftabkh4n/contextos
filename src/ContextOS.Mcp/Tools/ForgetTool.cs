using System.ComponentModel;
using System.Text.Json;
using ContextOS.Core;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ContextOS.Mcp.Tools;

[McpServerToolType]
public sealed class ForgetTool(IMemoryStore store, WorkspaceContext ws, ILogger<ForgetTool> logger)
{
    [McpServerTool(Name = "forget")]
    [Description("Archives a memory that is wrong or outdated so recall, context and session start stop showing it. Get the id from recall. The row is kept in the local database, not deleted. To replace a fact, prefer remember with supersedes. Returns JSON {id, message}.")]
    public async Task<string> ForgetAsync(
        [Description("Memory id, as returned by recall")] string id,
        [Description("Optional note on why, written to the log as length and hash only")] string? reason = null,
        CancellationToken ct = default)
    {
        Memory memory = await LoadActiveAsync(store, ws.WorkspaceId, id, ct);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await store.ArchiveManyAsync([memory.Id], ArchiveReasons.Forgotten, ct);

            logger.LogInformation(
                "forget: id={Id} reasonLength={Length} reasonHash={Hash} elapsed={ElapsedMs}ms",
                memory.Id, reason?.Length ?? 0,
                reason is null ? "-" : RememberTool.ContentFingerprint(reason), sw.ElapsedMilliseconds);

            string preview = memory.Content.Length <= 60 ? memory.Content : memory.Content[..60] + "...";
            return JsonSerializer.Serialize(new { id = memory.Id, message = $"Forgot: {preview}" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "forget: failed workspace={WorkspaceId} id={Id}", ws.WorkspaceId, memory.Id);
            throw new InvalidOperationException("Failed to forget memory. Check the server logs for details.");
        }
    }

    /// <summary>
    /// Returns the active memory <paramref name="id"/> in <paramref name="workspaceId"/>.
    /// Throws <see cref="McpException"/> when the id is blank, unknown, from another
    /// workspace, or already archived. The SDK passes an McpException message to the
    /// agent; other exception messages are replaced with a generic one.
    /// </summary>
    internal static async Task<Memory> LoadActiveAsync(
        IMemoryStore store, string workspaceId, string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new McpException("id must not be empty.");

        Memory? memory = await store.GetMemoryByIdAsync(id, ct);
        // Same message for "unknown" and "other workspace": do not reveal other workspaces' ids.
        if (memory is null || memory.WorkspaceId != workspaceId)
            throw new McpException($"No memory with id {id} in this workspace.");
        if (memory.ArchivedAt is not null)
            throw new McpException($"Memory {id} is already archived.");
        return memory;
    }
}
