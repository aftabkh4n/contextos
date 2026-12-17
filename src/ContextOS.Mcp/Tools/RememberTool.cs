using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContextOS.Core;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace ContextOS.Mcp.Tools;

[McpServerToolType]
public sealed class RememberTool(IMemoryStore store, WorkspaceContext ws, ILogger<RememberTool> logger)
{
    private static readonly HashSet<string> ValidTypes =
        [MemoryTypes.Note, MemoryTypes.Decision, MemoryTypes.Gotcha, MemoryTypes.Todo, MemoryTypes.Skill];

    [McpServerTool(Name = "remember")]
    [Description("Saves a memory for this workspace so later sessions can recall it. Stored verbatim in a local SQLite file. Memories not recalled for 90 days (default) are archived. Returns JSON {id, message}.")]
    public async Task<string> RememberAsync(
        [Description("The text to store, kept verbatim")] string content,
        [Description("note (default), decision, gotcha, todo, or skill")] string type = "note",
        [Description("Comma-separated tags, for example auth,api")] string? tags = null,
        [Description("0.0 to 1.0 (default 0.5). Higher ranks earlier in recall.")] double importance = 0.5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("content must not be empty.");
        if (!ValidTypes.Contains(type))
            throw new ArgumentException($"type must be one of: note, decision, gotcha, todo, skill. Got: {type}");
        if (importance < 0.0 || importance > 1.0)
            throw new ArgumentException($"importance must be between 0.0 and 1.0. Got: {importance}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            Memory memory = await store.AddMemoryAsync(
                ws.WorkspaceId, type, content, tags: tags, importance: importance, ct: ct);

            logger.LogInformation(
                "remember: id={Id} type={Type} length={Length} hash={Hash} elapsed={ElapsedMs}ms",
                memory.Id, type, content.Length, ContentFingerprint(content), sw.ElapsedMilliseconds);

            string preview = content.Length <= 60 ? content : content[..60] + "...";
            return JsonSerializer.Serialize(new { id = memory.Id, message = $"Remembered: {preview}" });
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "remember: failed workspace={WorkspaceId} type={Type} length={Length}",
                ws.WorkspaceId, type, content.Length);
            throw new InvalidOperationException("Failed to store memory. Check the server logs for details.");
        }
    }

    internal static string ContentFingerprint(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8].ToLowerInvariant();
}
