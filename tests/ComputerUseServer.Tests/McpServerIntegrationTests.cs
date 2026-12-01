using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace ComputerUseServer.Tests;

public class McpServerIntegrationTests
{
    private static string GetServerExePath()
    {
        string repoRoot = RepoLocator.FindRepoRoot();
        string releaseExe = Path.Combine(repoRoot, "src", "bin", "Release", "net10.0-windows10.0.22621.0", "ComputerUseServer.exe");
        if (File.Exists(releaseExe)) return releaseExe;

        string localExe = Path.Combine(AppContext.BaseDirectory, "ComputerUseServer.exe");
        if (File.Exists(localExe)) return localExe;

        throw new FileNotFoundException("ComputerUseServer.exe not found.");
    }

    private static Process StartMcpProcess()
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
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ComputerUseServer.exe --mcp");
    }

    private static async Task<JsonObject> ReadJsonLineAsync(StreamReader reader, int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        string? line = await reader.ReadLineAsync(cts.Token);
        Assert.NotNull(line);
        return JsonNode.Parse(line!)!.AsObject();
    }

    [Fact]
    public async Task McpInitializeToolsResourcesPromptsAndNonBlockingPingAndCancel()
    {
        using var proc = StartMcpProcess();
        try
        {
            // 1. initialize (protocol negotiation)
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
            await proc.StandardInput.FlushAsync();
            var initResp = await ReadJsonLineAsync(proc.StandardOutput);
            Assert.Equal("2025-03-26", initResp["result"]?["protocolVersion"]?.GetValue<string>());

            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

            // 2. tools/list + format/quality check
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            await proc.StandardInput.FlushAsync();
            var toolsResp = await ReadJsonLineAsync(proc.StandardOutput);
            var tools = toolsResp["result"]?["tools"]?.AsArray();
            Assert.NotNull(tools);
            Assert.Equal(21, tools!.Count);

            var getWinState = tools.First(t => t?["name"]?.GetValue<string>() == "computer_get_window_state")!.AsObject();
            var props = getWinState["inputSchema"]?["properties"]?.AsObject();
            Assert.NotNull(props?["format"]);
            Assert.NotNull(props?["quality"]);

            // 3. resources/list & prompts/list
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":4,"method":"prompts/list"}""");
            await proc.StandardInput.FlushAsync();
            var resResp = await ReadJsonLineAsync(proc.StandardOutput);
            var promptResp = await ReadJsonLineAsync(proc.StandardOutput);
            Assert.Empty(resResp["result"]?["resources"]?.AsArray()!);
            Assert.Empty(promptResp["result"]?["prompts"]?.AsArray()!);

            // 4. Non-blocking ping while computer_wait(3000ms) runs
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":3000}}}""");
            await proc.StandardInput.FlushAsync();
            await Task.Delay(120);

            var sw = Stopwatch.StartNew();
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":11,"method":"ping"}""");
            await proc.StandardInput.FlushAsync();

            var first = await ReadJsonLineAsync(proc.StandardOutput, 5000);
            sw.Stop();
            Assert.Equal(11, first["id"]?.GetValue<int>());
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Ping was blocked for {sw.ElapsedMilliseconds}ms");

            var waitDone = await ReadJsonLineAsync(proc.StandardOutput, 6000);
            Assert.Equal(10, waitDone["id"]?.GetValue<int>());
            Assert.False(waitDone["result"]?["isError"]?.GetValue<bool>());

            // 5. notifications/cancelled interrupts computer_wait(10000ms)
            var cancelSw = Stopwatch.StartNew();
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"computer_wait","arguments":{"ms":10000}}}""");
            await proc.StandardInput.FlushAsync();
            await Task.Delay(150);

            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":20}}""");
            await proc.StandardInput.FlushAsync();

            var cancelResp = await ReadJsonLineAsync(proc.StandardOutput, 4000);
            cancelSw.Stop();
            Assert.Equal(20, cancelResp["id"]?.GetValue<int>());
            Assert.True(cancelResp["result"]?["isError"]?.GetValue<bool>());
            Assert.Contains("cancelled", cancelResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(cancelSw.ElapsedMilliseconds < 2500, $"Cancel took too long: {cancelSw.ElapsedMilliseconds}ms");

            // 6. computer_js end-to-end via MCP
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":30,"method":"tools/call","params":{"name":"computer_js","arguments":{"code":"globalThis.mcpVal = 7 * 6; return globalThis.mcpVal;"}}}""");
            await proc.StandardInput.FlushAsync();
            var jsResp = await ReadJsonLineAsync(proc.StandardOutput, 10000);
            Assert.Equal(30, jsResp["id"]?.GetValue<int>());
            Assert.False(jsResp["result"]?["isError"]?.GetValue<bool>());
            Assert.Contains("42", jsResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "");

            proc.StandardInput.Close();
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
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
    public async Task CliSelfTestPassesAllProbes()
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
        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"self-test exited {proc.ExitCode}: {stderr}");
        var obj = JsonNode.Parse(stdout)!.AsObject();
        Assert.Equal("ok", obj["status"]?.GetValue<string>());
        Assert.Equal(40, obj["inputStructBytes"]?.GetValue<int>());
        Assert.True(obj["wgcSupported"]?.GetValue<bool>());
        Assert.True(obj["ocrAvailable"]?.GetValue<bool>());
        Assert.True(obj["uiaAvailable"]?.GetValue<bool>());
        Assert.True(obj["nodeReplAvailable"]?.GetValue<bool>());
    }
}
