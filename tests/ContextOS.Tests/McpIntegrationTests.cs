using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ContextOS.Tests;

/// <summary>
/// End-to-end tests that spawn the MCP server as a subprocess and exercise it
/// via line-delimited JSON-RPC 2.0 over stdio.
///
/// Requires the Mcp project to be built first (dotnet test handles this via
/// the ReferenceOutputAssembly=false project reference in ContextOS.Tests.csproj).
/// </summary>
[Trait("Category", "Integration")]
public sealed class McpIntegrationTests : IAsyncLifetime
{
    private Process? _server;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private Task<string>? _stderrTask;
    private string? _tempDir;
    private string? _dbPath;
    private int _nextId = 1;

    // -------------------------------------------------------------------------
    // Lifecycle
    // -------------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        string dll = McpTestHelpers.FindMcpDll();
        _tempDir = Path.Combine(Path.GetTempPath(), $"contextos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        string workspaceId = ComputeWorkspaceId(_tempDir);
        _dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".contextos", $"{workspaceId}.db");

        var psi = new ProcessStartInfo("dotnet", $"exec \"{dll}\"")
        {
            WorkingDirectory = _tempDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        _server = Process.Start(psi)!;
        _stdin = _server.StandardInput;
        _stdout = _server.StandardOutput;

        // Drain stderr in the background. If we block on WaitForExit without draining,
        // the process can deadlock when its stderr pipe buffer fills.
        _stderrTask = _server.StandardError.ReadToEndAsync();

        // Wait up to 2 s for the server to be alive. If it exits before then, it
        // died at startup — surface the full stderr instead of a cryptic Broken pipe.
        using var startupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task exitTask = _server.WaitForExitAsync(startupCts.Token);
        Task delayTask = Task.Delay(TimeSpan.FromSeconds(2), startupCts.Token);

        if (await Task.WhenAny(exitTask, delayTask) == exitTask)
        {
            string stderr = await _stderrTask.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException(
                $"MCP server subprocess died during startup. Exit code: {_server.ExitCode}.\n" +
                $"Stderr:\n{stderr}");
        }
    }

    public async Task DisposeAsync()
    {
        try { _server?.Kill(); } catch { /* already exited */ }
        try
        {
            if (_server is not null)
                await _server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { /* timeout — proceed with cleanup anyway */ }
        _server?.Dispose();

        // Brief yield so the OS has time to release file handles after process exit.
        await Task.Delay(200);

        if (_tempDir is not null && Directory.Exists(_tempDir))
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }

        if (_dbPath is not null && File.Exists(_dbPath))
            File.Delete(_dbPath);

        await Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Initialize_Handshake_Succeeds()
    {
        using JsonDocument response = await SendRequestAsync("initialize", new
        {
            protocolVersion = "2024-11-05",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0" }
        });

        Assert.True(response.RootElement.TryGetProperty("result", out _),
            $"Expected 'result' in initialize response. Got: {response.RootElement}");
    }

    [Fact]
    public async Task Initialize_EmptyWorkspace_InstructionsContainsFriendlyMessage()
    {
        // _tempDir has no git and no stored memories, so auto-hydration must return the friendly empty message.
        using JsonDocument response = await SendRequestAsync("initialize", new
        {
            protocolVersion = "2024-11-05",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0" }
        });

        JsonElement result = response.RootElement.GetProperty("result");
        Assert.True(result.TryGetProperty("instructions", out JsonElement instrEl),
            $"Expected 'instructions' field in initialize result. Got: {result}");
        string instructions = instrEl.GetString()!;
        Assert.Contains("no stored memory", instructions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ToolsList_ContainsRememberAndRecall()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await SendRequestAsync("tools/list", new { });

        JsonElement tools = response.RootElement.GetProperty("result").GetProperty("tools");
        var names = tools.EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToHashSet();

        Assert.Contains("remember", names);
        Assert.Contains("recall", names);
        Assert.Contains("forget", names);
    }

    [Fact]
    public async Task Remember_ValidInput_ReturnsId()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await CallToolAsync("remember", new
        {
            content = "the deployment pipeline runs on GitHub Actions",
            type = "note"
        });

        JsonElement result = response.RootElement.GetProperty("result");
        Assert.False(IsError(result), $"Expected isError=false. Response: {result}");

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using JsonDocument payload = JsonDocument.Parse(text);
        Assert.True(payload.RootElement.TryGetProperty("id", out _), "Expected 'id' field in response payload");
        Assert.True(payload.RootElement.TryGetProperty("message", out _), "Expected 'message' field in response payload");
    }

    [Fact]
    public async Task Recall_MatchesStoredMemory()
    {
        await DoInitHandshakeAsync();

        // Store a distinguishable memory.
        using JsonDocument remResp = await CallToolAsync("remember", new
        {
            content = "Redis is used for session caching with a 30 minute TTL",
            type = "note"
        });
        Assert.False(IsError(remResp.RootElement.GetProperty("result")),
            "remember call unexpectedly failed");

        // Recall it by keyword.
        using JsonDocument response = await CallToolAsync("recall", new { query = "Redis session cache", k = 3 });
        JsonElement result = response.RootElement.GetProperty("result");
        Assert.False(IsError(result), $"Expected isError=false on recall. Response: {result}");

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("Redis", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Remember_EmptyContent_ReturnsIsError()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await CallToolAsync("remember", new { content = "", type = "note" });
        JsonElement result = response.RootElement.GetProperty("result");

        Assert.True(IsError(result),
            $"Expected isError=true for empty content. Response: {result}");
    }

    [Fact]
    public async Task Remember_InvalidType_ReturnsIsError()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await CallToolAsync("remember", new { content = "some memory", type = "invalid_type" });
        JsonElement result = response.RootElement.GetProperty("result");

        Assert.True(IsError(result),
            $"Expected isError=true for invalid type. Response: {result}");
    }

    [Fact]
    public async Task ToolsList_EveryToolAndParameterIsDescribed()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await SendRequestAsync("tools/list", new { });

        JsonElement tools = response.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(5, tools.GetArrayLength());
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            string name = tool.GetProperty("name").GetString()!;
            string description = tool.GetProperty("description").GetString()!;
            // A tool description says what it does and what it returns, not just a phrase.
            Assert.True(description.Length >= 80, $"{name}: description too short: {description}");

            foreach (JsonProperty param in tool.GetProperty("inputSchema").GetProperty("properties").EnumerateObject())
            {
                Assert.True(param.Value.TryGetProperty("description", out JsonElement d)
                        && d.GetString()!.Length >= 10,
                    $"{name}.{param.Name}: missing or too short description");
            }
        }
    }

    [Fact]
    public async Task Forget_Twice_SecondErrorTellsAgentItIsAlreadyArchived()
    {
        await DoInitHandshakeAsync();

        using JsonDocument rem = await CallToolAsync("remember", new { content = "rate limit is 100 per minute" });
        string id = ToolPayloadId(rem);

        using JsonDocument first = await CallToolAsync("forget", new { id });
        Assert.False(IsError(first.RootElement.GetProperty("result")));

        using JsonDocument second = await CallToolAsync("forget", new { id });
        JsonElement result = second.RootElement.GetProperty("result");
        Assert.True(IsError(result));
        Assert.Contains("already archived", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ParallelCalls_DuringSupersede_AllSucceed()
    {
        await DoInitHandshakeAsync();

        using JsonDocument rem = await CallToolAsync("remember", new { content = "deploy target is staging-eu" });
        string oldId = ToolPayloadId(rem);

        // Send a burst without waiting, the way a client issues parallel tool calls.
        var ids = new List<int>();
        async Task SendAsync(string tool, object arguments)
        {
            int id = _nextId++;
            ids.Add(id);
            string json = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments }
            });
            await _stdin!.WriteLineAsync(json);
        }

        await SendAsync("remember", new { content = "deploy target is prod-eu", supersedes = oldId });
        for (int i = 0; i < 30; i++)
        {
            await SendAsync("recall", new { query = "deploy target", k = 3 });
            await SendAsync("remember", new { content = $"parallel note {i}" });
        }
        await _stdin!.FlushAsync();

        var failures = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        int seen = 0;
        while (seen < ids.Count)
        {
            string? line = await _stdout!.ReadLineAsync(cts.Token);
            Assert.NotNull(line);
            using JsonDocument doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("id", out JsonElement idEl) || !ids.Contains(idEl.GetInt32()))
                continue;
            seen++;
            JsonElement result = doc.RootElement.GetProperty("result");
            if (IsError(result))
                failures.Add(result.ToString());
        }

        Assert.Empty(failures);
    }

    private static string ToolPayloadId(JsonDocument response)
    {
        string text = response.RootElement.GetProperty("result")
            .GetProperty("content")[0].GetProperty("text").GetString()!;
        using JsonDocument payload = JsonDocument.Parse(text);
        return payload.RootElement.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task ToolsList_ContainsContext()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await SendRequestAsync("tools/list", new { });

        JsonElement tools = response.RootElement.GetProperty("result").GetProperty("tools");
        var names = tools.EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToHashSet();

        Assert.Contains("context", names);
    }

    [Fact]
    public async Task Context_NoArgs_ReturnsMarkdownWithAllSectionHeaders()
    {
        await DoInitHandshakeAsync();

        using JsonDocument response = await CallToolAsync("context", new { });

        JsonElement result = response.RootElement.GetProperty("result");
        Assert.False(IsError(result), $"Expected isError=false. Response: {result}");

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("# ContextOS workspace:", text);
    }

    [Fact]
    public async Task ServerRemainsAlive_AfterToolError()
    {
        await DoInitHandshakeAsync();

        // Bad call.
        using JsonDocument errResp = await CallToolAsync("remember", new { content = "" });
        Assert.True(IsError(errResp.RootElement.GetProperty("result")),
            "Expected error for empty content");

        // Server should still respond to valid calls.
        using JsonDocument goodResp = await CallToolAsync("remember", new
        {
            content = "server recovered after error",
            type = "note"
        });
        Assert.False(IsError(goodResp.RootElement.GetProperty("result")),
            "Expected success after earlier error");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task<JsonDocument> SendRequestAsync(string method, object @params)
    {
        int id = _nextId++;
        var request = new { jsonrpc = "2.0", id, method, @params };
        string json = JsonSerializer.Serialize(request);
        await _stdin!.WriteLineAsync(json);
        await _stdin.FlushAsync();
        return await ReadResponseAsync(id);
    }

    private Task<JsonDocument> CallToolAsync(string toolName, object arguments) =>
        SendRequestAsync("tools/call", new { name = toolName, arguments });

    private async Task DoInitHandshakeAsync()
    {
        using JsonDocument _ = await SendRequestAsync("initialize", new
        {
            protocolVersion = "2024-11-05",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0" }
        });

        // Notification — no response expected.
        string notif = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized",
            @params = new { }
        });
        await _stdin!.WriteLineAsync(notif);
        await _stdin.FlushAsync();
    }

    private async Task<JsonDocument> ReadResponseAsync(int id)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            string? line = await _stdout!.ReadLineAsync(cts.Token);
            if (line is null)
            {
                // Stdout closed — server died. Collect stderr for diagnostics.
                string stderr = await (_stderrTask ?? Task.FromResult("(stderr not captured)"))
                    .WaitAsync(TimeSpan.FromSeconds(3));
                int code = (_server?.HasExited == true) ? _server.ExitCode : -1;
                throw new InvalidOperationException(
                    $"MCP server subprocess died during test. Exit code: {code}.\n" +
                    $"Stderr:\n{stderr}");
            }
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith('{'))
                continue;

            var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out JsonElement idEl) && idEl.GetInt32() == id)
                return doc;
            doc.Dispose();
        }
    }

    private static bool IsError(JsonElement result) =>
        result.TryGetProperty("isError", out JsonElement el) && el.GetBoolean();

    private static string ComputeWorkspaceId(string path) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path)))[..16].ToLowerInvariant();
}
