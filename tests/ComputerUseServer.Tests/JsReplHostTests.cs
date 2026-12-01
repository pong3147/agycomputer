using System.Diagnostics;
using Xunit;

namespace ComputerUseServer.Tests;

public class JsReplHostTests
{
    [Fact]
    public async Task ReplPersistsStateAcrossCallsAndResetsCleanly()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var r1 = await repl.EvalAsync("globalThis.counter = (globalThis.counter || 0) + 41; return globalThis.counter;");
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal("41", r1.Value);

        var r2 = await repl.EvalAsync("globalThis.counter += 1; write('hi'); return globalThis.counter;");
        Assert.True(r2.Ok, r2.Error);
        Assert.Equal("hi", r2.Output);
        Assert.Equal("42", r2.Value);

        repl.Reset();
        var r3 = await repl.EvalAsync("return typeof globalThis.counter;");
        Assert.True(r3.Ok, r3.Error);
        Assert.Equal("undefined", r3.Value);
    }

    [Fact]
    public async Task ReplSandboxBlocksCodeGenerationEscapeAndFetch()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var escape = await repl.EvalAsync("return this.constructor.constructor('return process')();");
        Assert.False(escape.Ok);
        Assert.NotNull(escape.Error);

        var fetchCheck = await repl.EvalAsync("return typeof fetch;");
        Assert.True(fetchCheck.Ok, fetchCheck.Error);
        Assert.Equal("undefined", fetchCheck.Value);
    }

    [Fact]
    public async Task ReplTimeoutInterruptsLongRpcQuickly()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var sw = Stopwatch.StartNew();
        var res = await repl.EvalAsync("await sky.wait(10000); return 'done';", timeoutMs: 1000);
        sw.Stop();

        Assert.False(res.Ok);
        Assert.Contains("timed out", res.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Expected fast timeout cancellation, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task ReplDoesNotDeadlockOnLargeStderrOutput()
    {
        string tempWorker = Path.Combine(Path.GetTempPath(), $"agy_stderr_worker_{Guid.NewGuid():N}.mjs");
        await File.WriteAllTextAsync(tempWorker, """
import readline from "node:readline";
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
process.stdout.write(JSON.stringify({ type: "ready" }) + "\n");
rl.on("line", (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  if (msg.type === "eval") {
    const chunk = "W".repeat(1024) + "\n";
    for (let i = 0; i < 40; i++) process.stderr.write(chunk);
    process.stdout.write(JSON.stringify({ type: "eval_result", id: msg.id, ok: true, value: "survived" }) + "\n");
  }
});
""");
        try
        {
            using var svc = new ComputerUseService();
            using var repl = new JsReplHost(svc, tempWorker);

            var res = await repl.EvalAsync("return 1;", timeoutMs: 5000);
            Assert.True(res.Ok, res.Error);
            Assert.Equal("survived", res.Value);
        }
        finally
        {
            if (File.Exists(tempWorker)) File.Delete(tempWorker);
        }
    }
}
