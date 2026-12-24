using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace ComputerUseServer.Tests;

public class McpServerIntegrationTests
{
    private static string GetServerExePath()
    {
        // ALWAYS prefer the freshly built ComputerUseServer.exe copied alongside the test assembly
        // by ProjectReference (never prefer a potentially stale src/bin/Release binary).
        string localExe = Path.Combine(AppContext.BaseDirectory, "ComputerUseServer.exe");
        if (File.Exists(localExe))
            return localExe;

        throw new FileNotFoundException(
            $"Freshly built ComputerUseServer.exe not found alongside test assembly in '{AppContext.BaseDirectory}'.");
    }

    private sealed class McpProcessSession : IDisposable
    {
        public Process Process { get; }
        private readonly ConcurrentQueue<string> _stderrLines = new();

        public McpProcessSession()
        {
            var psi = new ProcessStartInfo
            {
                FileName = GetServerExePath(),
                Arguments = "--mcp",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            Process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start ComputerUseServer.exe --mcp");

            // Always drain StandardError asynchronously so pipe buffers can never fill and deadlock.
            Process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                    _stderrLines.Enqueue(e.Data);
            };
            Process.BeginErrorReadLine();
        }

        public string GetStderrSummary() => string.Join("\n", _stderrLines);

        public async Task SendLineAsync(string jsonLine)
        {
            await Process.StandardInput.WriteLineAsync(jsonLine);
            await Process.StandardInput.FlushAsync();
        }

        public async Task<JsonObject> ReadJsonLineAsync(int timeoutMs = 10000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            string? line = await Process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.True(line != null, $"Expected JSON-RPC line from MCP server stdout, got EOF. Stderr: {GetStderrSummary()}");
            return JsonNode.Parse(line!)!.AsObject();
        }

        public async Task<int> CloseStdinAndWaitForExitAsync(TimeSpan? timeout = null)
        {
            Process.StandardInput.Close();
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            await Process.WaitForExitAsync(cts.Token);
            return Process.ExitCode;
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                try { Process.Kill(entireProcessTree: true); } catch { }
                try { Process.WaitForExit(3000); } catch { }
            }
            Process.Dispose();
        }
    }

    [Fact]
    public async Task McpInitializeToolsResourcesPromptsAndNonBlockingPingAndCancel()
    {
        using var mcp = new McpProcessSession();

        // 1. initialize (protocol negotiation & clean capabilities)
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        var initResp = await mcp.ReadJsonLineAsync();
        Assert.Equal("2025-03-26", initResp["result"]?["protocolVersion"]?.GetValue<string>());
        var caps = initResp["result"]?["capabilities"]?.AsObject();
        Assert.NotNull(caps);
        Assert.True(caps!.ContainsKey("tools"));
        Assert.False(caps.ContainsKey("resources"), "Unused 'resources' capability should not be advertised.");
        Assert.False(caps.ContainsKey("prompts"), "Unused 'prompts' capability should not be advertised.");

        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        // 2. tools/list: 22 tools, compact schema, annotations, <=64-char namespaced MCP names, computer_release_inputs + full computer_sequence step schema
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var toolsResp = await mcp.ReadJsonLineAsync();
        var tools = toolsResp["result"]?["tools"]?.AsArray();
        Assert.NotNull(tools);
        Assert.Equal(22, tools!.Count);

        int toolsJsonBytes = Encoding.UTF8.GetByteCount(tools.ToJsonString());
        Assert.True(toolsJsonBytes <= 18000, $"Expected compact tools/list JSON <= 18000 bytes, actual: {toolsJsonBytes}.");

        var expectedReadOnly = new HashSet<string>(StringComparer.Ordinal)
        {
            "computer_list_apps", "computer_list_windows", "computer_get_window",
            "computer_get_window_state", "computer_inspect_region", "computer_screenshot", "computer_wait"
        };
        foreach (var toolNode in tools)
        {
            var toolObj = toolNode!.AsObject();
            string name = toolObj["name"]!.GetValue<string>();
            string namespacedName = $"mcp_computer-use_computer-use-desktop_{name}";
            Assert.True(namespacedName.Length <= 64,
                $"Namespaced MCP tool name '{namespacedName}' is {namespacedName.Length} chars (limit 64).");
            var ann = toolObj["annotations"]?.AsObject();
            Assert.True(ann != null, $"Tool '{name}' is missing MCP annotations.");
            Assert.True(ann!.ContainsKey("readOnlyHint"), $"Tool '{name}' missing readOnlyHint.");
            Assert.True(ann.ContainsKey("destructiveHint"), $"Tool '{name}' missing destructiveHint.");
            Assert.True(ann.ContainsKey("idempotentHint"), $"Tool '{name}' missing idempotentHint.");
            Assert.True(ann.ContainsKey("openWorldHint"), $"Tool '{name}' missing openWorldHint.");
            Assert.Equal(expectedReadOnly.Contains(name), ann["readOnlyHint"]!.GetValue<bool>());
        }

        var toolNames = tools.Select(t => t?["name"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        Assert.Contains("computer_release_inputs", toolNames);

        var releaseTool = tools.First(t => t?["name"]?.GetValue<string>() == "computer_release_inputs")!.AsObject();
        Assert.NotNull(releaseTool["inputSchema"]?["properties"]?["release_common_modifiers"]);

        var getWinState = tools.First(t => t?["name"]?.GetValue<string>() == "computer_get_window_state")!.AsObject();
        var winStateProps = getWinState["inputSchema"]?["properties"]?.AsObject();
        Assert.NotNull(winStateProps?["format"]);
        Assert.Equal("jpeg", winStateProps?["format"]?["default"]?.GetValue<string>());
        Assert.NotNull(winStateProps?["quality"]);
        Assert.NotNull(winStateProps?["ocr_lang"]);
        Assert.NotNull(winStateProps?["include_popups"]);
        Assert.NotNull(winStateProps?["include_bounds"]);
        Assert.False(winStateProps?["include_bounds"]?["default"]?.GetValue<bool>());
        Assert.Equal(150, winStateProps?["max_elements"]?["default"]?.GetValue<int>());
        Assert.Equal(1280, winStateProps?["max_width"]?["default"]?.GetValue<int>());

        var screenshotTool = tools.First(t => t?["name"]?.GetValue<string>() == "computer_screenshot")!.AsObject();
        Assert.Equal(1280, screenshotTool["inputSchema"]?["properties"]?["max_width"]?["default"]?.GetValue<int>());

        var seqTool = tools.First(t => t?["name"]?.GetValue<string>() == "computer_sequence")!.AsObject();
        var stepProps = seqTool["inputSchema"]?["properties"]?["steps"]?["items"]?["properties"]?.AsObject();
        Assert.NotNull(stepProps);
        string[] expectedStepProps =
        {
            "type", "key", "keys", "repeat", "interval_ms", "duration_ms", "hold_ms",
            "scancode", "allow_screen_reader_keys", "x", "y", "element_index",
            "screenshot_id", "dx", "dy", "steps", "button", "click_count", "clicks",
            "modifiers", "text", "method", "clear_first", "press_enter", "sensitive",
            "ms", "direction", "scroll_x", "scroll_y"
        };
        foreach (string prop in expectedStepProps)
        {
            Assert.True(stepProps!.ContainsKey(prop), $"computer_sequence.steps.items.properties missing '{prop}'.");
        }

        // 3. resources/list & prompts/list
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":4,"method":"prompts/list"}""");
        var resResp = await mcp.ReadJsonLineAsync();
        var promptResp = await mcp.ReadJsonLineAsync();
        Assert.Empty(resResp["result"]?["resources"]?.AsArray()!);
        Assert.Empty(promptResp["result"]?["prompts"]?.AsArray()!);

        // 4. Non-blocking ping while computer_wait(2500ms) runs
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":2500}}}""");
        var sw = Stopwatch.StartNew();
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":11,"method":"ping"}""");

        var first = await mcp.ReadJsonLineAsync(5000);
        sw.Stop();
        Assert.Equal(11, first["id"]?.GetValue<int>());
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Ping was blocked for {sw.ElapsedMilliseconds}ms");

        var waitDone = await mcp.ReadJsonLineAsync(6000);
        Assert.Equal(10, waitDone["id"]?.GetValue<int>());
        Assert.False(waitDone["result"]?["isError"]?.GetValue<bool>());

        // 5. notifications/cancelled interrupts computer_wait(10000ms)
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":10000}}}""");
        // Deterministic barrier: ping round-trip guarantees request 20 has been read and dispatched.
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":21,"method":"ping"}""");
        var barrierResp = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(21, barrierResp["id"]?.GetValue<int>());

        var cancelSw = Stopwatch.StartNew();
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":20}}""");

        var cancelResp = await mcp.ReadJsonLineAsync(4000);
        cancelSw.Stop();
        Assert.Equal(20, cancelResp["id"]?.GetValue<int>());
        Assert.True(cancelResp["result"]?["isError"]?.GetValue<bool>());
        Assert.Contains("cancelled", cancelResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(cancelSw.ElapsedMilliseconds < 2500, $"Cancel took too long: {cancelSw.ElapsedMilliseconds}ms");

        // 6. computer_release_inputs succeeds via MCP
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":25,"method":"tools/call","params":{"name":"computer_release_inputs","arguments":{"release_common_modifiers":false}}}""");
        var relResp = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(25, relResp["id"]?.GetValue<int>());
        Assert.False(relResp["result"]?["isError"]?.GetValue<bool>());
        var relPayload = JsonNode.Parse(relResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("ok", relPayload["status"]?.GetValue<string>());
        Assert.NotNull(relPayload["keysReleased"]);
        Assert.NotNull(relPayload["mouseButtonsReleased"]);

        // 7. computer_js end-to-end via MCP
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":30,"method":"tools/call","params":{"name":"computer_js","arguments":{"code":"globalThis.mcpVal = 7 * 6; return globalThis.mcpVal;"}}}""");
        var jsResp = await mcp.ReadJsonLineAsync(10000);
        Assert.Equal(30, jsResp["id"]?.GetValue<int>());
        Assert.False(jsResp["result"]?["isError"]?.GetValue<bool>());
        Assert.Contains("42", jsResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "");

        // 8. computer_js oversized output caps cleanly and surfaces warnings via MCP
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":31,"method":"tools/call","params":{"name":"computer_js","arguments":{"code":"write('START_' + 'X'.repeat(25000) + '_END'); return 'ok';"}}}""");
        var jsCapResp = await mcp.ReadJsonLineAsync(10000);
        Assert.Equal(31, jsCapResp["id"]?.GetValue<int>());
        Assert.False(jsCapResp["result"]?["isError"]?.GetValue<bool>());
        var jsCapPayload = JsonNode.Parse(jsCapResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        string? cappedOut = jsCapPayload["output"]?.GetValue<string>();
        Assert.NotNull(cappedOut);
        Assert.True(cappedOut!.Length <= JsReplHost.MaxOutputCharsPerEval);
        var capWarnings = jsCapPayload["warnings"]?.AsArray();
        Assert.NotNull(capWarnings);
        Assert.NotEmpty(capWarnings!);

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpReleaseAllInputsBypassesToolLockAndCancelsInFlightRequest()
    {
        using var mcp = new McpProcessSession();

        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":60,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":10000}}}""");
        // Deterministic barrier: ping round-trip guarantees request 60 has been read and dispatched.
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":61,"method":"ping"}""");
        var barrier = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(61, barrier["id"]?.GetValue<int>());

        var sw = Stopwatch.StartNew();
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":62,"method":"tools/call","params":{"name":"computer_release_inputs","arguments":{"release_common_modifiers":false}}}""");

        // Response order between cancelled id=60 and emergency id=62 can vary under async scheduling.
        var r1 = await mcp.ReadJsonLineAsync(2500);
        var r2 = await mcp.ReadJsonLineAsync(2500);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2500, $"Emergency release took too long: {sw.ElapsedMilliseconds}ms.");

        var byId = new Dictionary<int, JsonObject>
        {
            [r1["id"]!.GetValue<int>()] = r1,
            [r2["id"]!.GetValue<int>()] = r2
        };

        Assert.True(byId.TryGetValue(62, out var relResp), "Missing response for computer_release_inputs (id=62).");
        Assert.True(byId.TryGetValue(60, out var waitResp), "Missing response for cancelled computer_wait (id=60).");

        Assert.False(relResp!["result"]?["isError"]?.GetValue<bool>());
        var relPayload = JsonNode.Parse(relResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("ok", relPayload["status"]?.GetValue<string>());
        Assert.True((relPayload["cancelledActiveRequests"]?.GetValue<int>() ?? 0) >= 1,
            "Expected computer_release_inputs to cancel at least 1 active request.");

        Assert.True(waitResp!["result"]?["isError"]?.GetValue<bool>());
        Assert.Contains("cancelled", waitResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "", StringComparison.OrdinalIgnoreCase);

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpLockFreeReadOnlyToolsDoNotBlockBehindLongWait()
    {
        using var mcp = new McpProcessSession();

        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":70,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":2500}}}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":71,"method":"tools/call","params":{"name":"computer_list_windows","arguments":{}}}""");

        var sw = Stopwatch.StartNew();
        var first = await mcp.ReadJsonLineAsync(2000);
        sw.Stop();
        Assert.Equal(71, first["id"]?.GetValue<int>());
        Assert.False(first["result"]?["isError"]?.GetValue<bool>());
        Assert.True(sw.ElapsedMilliseconds < 1500, $"computer_list_windows was blocked for {sw.ElapsedMilliseconds}ms.");

        var waitDone = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(70, waitDone["id"]?.GetValue<int>());
        Assert.False(waitDone["result"]?["isError"]?.GetValue<bool>());

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpProtocolHardeningRejectsMalformedRequestsWithoutCrashing()
    {
        using var mcp = new McpProcessSession();

        // 1. Invalid JSON -> -32700 Parse error
        await mcp.SendLineAsync("{not-valid-json");
        var parseErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(-32700, parseErr["error"]?["code"]?.GetValue<int>());
        Assert.Null(parseErr["id"]);

        // 2. JSON-RPC batch array -> -32600 Invalid Request
        await mcp.SendLineAsync("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""");
        var batchErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(-32600, batchErr["error"]?["code"]?.GetValue<int>());

        // 3. Primitive JSON roots -> -32600 Invalid Request
        await mcp.SendLineAsync("\"hello\"");
        var strRootErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(-32600, strRootErr["error"]?["code"]?.GetValue<int>());

        await mcp.SendLineAsync("12345");
        var numRootErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(-32600, numRootErr["error"]?["code"]?.GetValue<int>());

        // 4. Non-string method -> -32600 Invalid Request
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":2,"method":123}""");
        var methodErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(2, methodErr["id"]?.GetValue<int>());
        Assert.Equal(-32600, methodErr["error"]?["code"]?.GetValue<int>());

        // 5. Non-object params on initialize -> -32602 Invalid params
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":3,"method":"initialize","params":[]}""");
        var initParamsErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(3, initParamsErr["id"]?.GetValue<int>());
        Assert.Equal(-32602, initParamsErr["error"]?["code"]?.GetValue<int>());

        // 6. Non-object params on notifications/cancelled (with id) -> -32602 Invalid params
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":4,"method":"notifications/cancelled","params":"bad"}""");
        var cancelParamsErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(4, cancelParamsErr["id"]?.GetValue<int>());
        Assert.Equal(-32602, cancelParamsErr["error"]?["code"]?.GetValue<int>());

        // 7. Non-object params on tools/call -> -32602 Invalid params
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":42}""");
        var callParamsErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(5, callParamsErr["id"]?.GetValue<int>());
        Assert.Equal(-32602, callParamsErr["error"]?["code"]?.GetValue<int>());

        // 8. Non-object arguments on tools/call -> -32602 Invalid params
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"computer_wait","arguments":"{}"}}""");
        var callArgsErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(6, callArgsErr["id"]?.GetValue<int>());
        Assert.Equal(-32602, callArgsErr["error"]?["code"]?.GetValue<int>());

        // 9. Unknown tool -> -32602 Invalid params
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"nonexistent_tool_xyz","arguments":{}}}""");
        var unknownToolErr = await mcp.ReadJsonLineAsync();
        Assert.Equal(7, unknownToolErr["id"]?.GetValue<int>());
        Assert.Equal(-32602, unknownToolErr["error"]?["code"]?.GetValue<int>());

        // 10. Server stayed alive and responsive throughout every malformed frame!
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":99,"method":"ping"}""");
        var pingResp = await mcp.ReadJsonLineAsync();
        Assert.Equal(99, pingResp["id"]?.GetValue<int>());
        Assert.NotNull(pingResp["result"]);

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpNotificationsWithoutIdEmitZeroResponseLines()
    {
        using var mcp = new McpProcessSession();

        // Send notifications without "id" (including non-object params on a notification).
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":999}}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":"bad"}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"ping"}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"tools/list"}""");
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");

        // Follow with a sentinel request; it MUST be the very first response emitted on stdout.
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":777,"method":"ping"}""");
        var firstResp = await mcp.ReadJsonLineAsync();
        Assert.Equal(777, firstResp["id"]?.GetValue<int>());
        Assert.NotNull(firstResp["result"]);

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpBlocksScreenReaderShortcutsWithoutSendingInput()
    {
        using var mcp = new McpProcessSession();

        string[] blockedChords = { "ctrl+alt+\\", "insert+q", "capslock+n" };
        for (int i = 0; i < blockedChords.Length; i++)
        {
            int id = 100 + i;
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "computer_press_key",
                    ["arguments"] = new JsonObject
                    {
                        ["key"] = blockedChords[i]
                    }
                }
            };

            await mcp.SendLineAsync(req.ToJsonString());
            var resp = await mcp.ReadJsonLineAsync(5000);
            Assert.Equal(id, resp["id"]?.GetValue<int>());
            Assert.True(resp["result"]?["isError"]?.GetValue<bool>(),
                $"Expected screen-reader shortcut '{blockedChords[i]}' to return isError=true.");
            string text = resp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
            Assert.Contains("Blocked screen-reader", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("allow_screen_reader_keys", text, StringComparison.OrdinalIgnoreCase);
        }

        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task McpStdinEofCancelsInFlightWaitCleanlyWithinTwoSeconds()
    {
        using var mcp = new McpProcessSession();

        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":50,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":10000}}}""");
        // Deterministic barrier: ping round-trip confirms computer_wait is already in-flight.
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":51,"method":"ping"}""");
        var barrierResp = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(51, barrierResp["id"]?.GetValue<int>());

        var sw = Stopwatch.StartNew();
        int exitCode = await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();

        Assert.Equal(0, exitCode);
        Assert.True(sw.ElapsedMilliseconds < 2000,
            $"Expected stdin EOF to cancel in-flight computer_wait(10000) within 2000ms, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task CliSelfTestReturnsValidCiSafeProbeSchema()
    {
        var psi = new ProcessStartInfo
        {
            FileName = GetServerExePath(),
            Arguments = "self-test",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ComputerUseServer.exe self-test");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            // Drain stdout and stderr concurrently so neither pipe can ever deadlock.
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            await proc.WaitForExitAsync(cts.Token);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            Assert.True(proc.ExitCode is 0 or 1, $"Unexpected self-test exit code {proc.ExitCode}: {stderr}");
            Assert.False(string.IsNullOrWhiteSpace(stdout), $"self-test produced empty stdout. stderr: {stderr}");

            var obj = JsonNode.Parse(stdout)!.AsObject();
            string? status = obj["status"]?.GetValue<string>();
            Assert.True(status is "ok" or "error", $"Unexpected status '{status}'.");
            Assert.Equal(proc.ExitCode == 0 ? "ok" : "error", status);

            Assert.Equal(40, obj["inputStructBytes"]?.GetValue<int>());

            // Assert every probe field has valid boolean/array/string types without assuming
            // optional hardware, OCR packs, or Node.js must exist on every CI runner.
            _ = AssertIsBoolean(obj, "wgcSupported");
            _ = AssertIsBoolean(obj, "wgcDeviceReady");
            bool ocrAvailable = AssertIsBoolean(obj, "ocrAvailable");
            _ = AssertIsBoolean(obj, "koreanOcrAvailable");
            _ = AssertIsBoolean(obj, "uiaAvailable");
            bool nodeReplAvailable = AssertIsBoolean(obj, "nodeReplAvailable");
            _ = AssertIsBoolean(obj, "desktopLocked");

            var availLangs = obj["availableOcrLanguages"]?.AsArray();
            Assert.NotNull(availLangs);
            foreach (var langNode in availLangs!)
            {
                string? tag = langNode?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(tag));
            }

            if (ocrAvailable)
            {
                string? ocrLang = obj["ocrLanguage"]?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(ocrLang));
            }

            if (nodeReplAvailable)
            {
                string? nodeVer = obj["nodeVersion"]?.GetValue<string>();
                string? permModel = obj["nodePermissionModel"]?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(nodeVer));
                Assert.True(
                    permModel is "--permission" or "--experimental-permission",
                    $"Unexpected nodePermissionModel: '{permModel}'.");
            }

            if (status == "error")
            {
                var errs = obj["errors"]?.AsArray();
                Assert.NotNull(errs);
                Assert.NotEmpty(errs!);
            }
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task InitializeNegotiatesLatestSupportedVersionForUnknownFutureVersion()
    {
        using var mcp = new McpProcessSession();
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":77,"method":"initialize","params":{"protocolVersion":"2099-01-01","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        var resp = await mcp.ReadJsonLineAsync(5000);
        Assert.Equal(77, resp["id"]?.GetValue<int>());
        Assert.Equal("2025-06-18", resp["result"]?["protocolVersion"]?.GetValue<string>());
        Assert.Equal(0, await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task McpStructuredErrorContractAndExtendedWaitParametersWorkEndToEnd()
    {
        using var mcp = new McpProcessSession();

        // 1. computer_click with both element_index and target returns structured INVALID_ARGUMENT
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":80,"method":"tools/call","params":{"name":"computer_click","arguments":{"window_id":1,"element_index":0,"target":{"name":"Save"}}}}""");
        var r1 = await mcp.ReadJsonLineAsync(5000);
        Assert.True(r1["result"]?["isError"]?.GetValue<bool>());
        var p1 = JsonNode.Parse(r1["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("error", p1["status"]?.GetValue<string>());
        Assert.Equal("INVALID_ARGUMENT", p1["code"]?.GetValue<string>());
        Assert.Equal("click", p1["operation"]?.GetValue<string>());
        Assert.Equal("none", p1["outcome"]?.GetValue<string>());

        // 2. computer_wait with empty target returns structured INVALID_ARGUMENT
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":81,"method":"tools/call","params":{"name":"computer_wait","arguments":{"window_id":1,"target":{}}}}""");
        var r2 = await mcp.ReadJsonLineAsync(5000);
        Assert.True(r2["result"]?["isError"]?.GetValue<bool>());
        var p2 = JsonNode.Parse(r2["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("INVALID_ARGUMENT", p2["code"]?.GetValue<string>());
        Assert.Equal("none", p2["outcome"]?.GetValue<string>());

        // 3. computer_wait with unknown after_screenshot_id returns structured STALE (or NO_WINDOW if window 1 invalid)
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":82,"method":"tools/call","params":{"name":"computer_wait","arguments":{"after_screenshot_id":"ss_missing_12345","timeout_ms":100}}}""");
        var r3 = await mcp.ReadJsonLineAsync(5000);
        Assert.True(r3["result"]?["isError"]?.GetValue<bool>());
        var p3 = JsonNode.Parse(r3["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.False(string.IsNullOrWhiteSpace(p3["code"]?.GetValue<string>()));
        Assert.Equal("none", p3["outcome"]?.GetValue<string>());

        // 4. computer_wait with BOTH after_screenshot_id and target rejects cleanly with INVALID_ARGUMENT
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":83,"method":"tools/call","params":{"name":"computer_wait","arguments":{"after_screenshot_id":"ss_1","target":{"name":"OK"}}}}""");
        var r4 = await mcp.ReadJsonLineAsync(5000);
        Assert.True(r4["result"]?["isError"]?.GetValue<bool>());
        var p4 = JsonNode.Parse(r4["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("INVALID_ARGUMENT", p4["code"]?.GetValue<string>());
        Assert.Equal("none", p4["outcome"]?.GetValue<string>());

        // 5. computer_js unhandled sky.* rejection preserves structured code/operation/outcome and hides worker.mjs stack
        await mcp.SendLineAsync("""{"jsonrpc":"2.0","id":84,"method":"tools/call","params":{"name":"computer_js","arguments":{"code":"await sky.click({ window_id: 1, element_index: 0, target: { name: 'OK' } });"}}}""");
        var r5 = await mcp.ReadJsonLineAsync(15000);
        Assert.True(r5["result"]?["isError"]?.GetValue<bool>());
        var p5 = JsonNode.Parse(r5["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "{}")!.AsObject();
        Assert.Equal("INVALID_ARGUMENT", p5["code"]?.GetValue<string>());
        Assert.Equal("click", p5["operation"]?.GetValue<string>());
        Assert.Equal("none", p5["outcome"]?.GetValue<string>());
        Assert.DoesNotContain("worker.mjs", p5["message"]?.GetValue<string>() ?? "", StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, await mcp.CloseStdinAndWaitForExitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ProgramParseArgsHandlesDoubleDashValuesAndInvariantCultureDoubles()
    {
        var opts = Program.ParseArgs(new[] { "--text", "--foo", "--path", "--weird", "--x", "12.5", "--y=34.75" });
        Assert.Equal("--foo", opts["text"]);
        Assert.Equal("--weird", opts["path"]);
        Assert.Equal(12.5, Program.GetNullableDoubleOpt(opts, "x"));
        Assert.Equal(34.75, Program.GetDoubleOpt(opts, "y", "from-y"));
    }

    private static bool AssertIsBoolean(JsonObject obj, string key)
    {
        bool result = false;
        Assert.True(obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue(out result),
            $"Expected boolean property '{key}' in self-test JSON.");
        return result;
    }
}
