using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace ComputerUseServer.Tests;

public class JsReplHostTests
{
    private static readonly byte[] MinimalValidPngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
    private static readonly byte[] MinimalValidJpegHeader = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };

    [Fact]
    public void TempDirIsPerProcessIsolatedAndNeverTouchesSiblingProcessDirs()
    {
        string expected = Path.Combine(ScreenCapture.TempRootDir, $"pid_{Environment.ProcessId}");
        Assert.Equal(expected, ScreenCapture.TempDir);

        // Spawn a short-lived real sibling process so we have a guaranteed live PID != Environment.ProcessId.
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("setTimeout(() => {}, 15000);");

        using var liveSibling = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start dummy sibling node process.");

        string isolatedRoot = Path.Combine(Path.GetTempPath(), $"agy_temp_iso_{Guid.NewGuid():N}");
        string realSiblingDir = Path.Combine(ScreenCapture.TempRootDir, $"pid_{liveSibling.Id}");
        string realSiblingFile = Path.Combine(realSiblingDir, "ss_sibling.png");

        try
        {
            int deadPid = FindUnusedPid();

            // 1. Verify CleanupStaleProcessDirs removes dead PID dirs while leaving current & live sibling dirs intact.
            string selfIsoDir = Path.Combine(isolatedRoot, $"pid_{Environment.ProcessId}");
            string liveIsoDir = Path.Combine(isolatedRoot, $"pid_{liveSibling.Id}");
            string deadIsoDir = Path.Combine(isolatedRoot, $"pid_{deadPid}");
            Directory.CreateDirectory(selfIsoDir);
            Directory.CreateDirectory(liveIsoDir);
            Directory.CreateDirectory(deadIsoDir);

            string selfIsoFile = Path.Combine(selfIsoDir, "ss_self.png");
            string liveIsoFile = Path.Combine(liveIsoDir, "ss_live.png");
            string deadIsoFile = Path.Combine(deadIsoDir, "ss_dead.png");
            File.WriteAllBytes(selfIsoFile, MinimalValidPngHeader);
            File.WriteAllBytes(liveIsoFile, MinimalValidPngHeader);
            File.WriteAllBytes(deadIsoFile, MinimalValidPngHeader);

            int removed = ScreenCapture.CleanupStaleProcessDirs(isolatedRoot);
            Assert.Equal(1, removed);
            Assert.False(Directory.Exists(deadIsoDir));
            Assert.True(File.Exists(selfIsoFile));
            Assert.True(File.Exists(liveIsoFile));

            // 2. Verify constructing and disposing ComputerUseService never touches a live sibling pid dir under TempRootDir.
            Directory.CreateDirectory(realSiblingDir);
            File.WriteAllBytes(realSiblingFile, MinimalValidPngHeader);

            using (var svc = new ComputerUseService())
            {
                Assert.True(Directory.Exists(ScreenCapture.TempDir));
                Assert.True(File.Exists(realSiblingFile));
            }
            Assert.True(File.Exists(realSiblingFile));
        }
        finally
        {
            try
            {
                if (!liveSibling.HasExited)
                    liveSibling.Kill(entireProcessTree: true);
            }
            catch { }

            try
            {
                if (Directory.Exists(isolatedRoot))
                    Directory.Delete(isolatedRoot, recursive: true);
            }
            catch { }

            try
            {
                if (Directory.Exists(realSiblingDir))
                    Directory.Delete(realSiblingDir, recursive: true);
            }
            catch { }
        }
    }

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
    public async Task ReplSandboxBlocksAllSixHostEscapeVectorsAndDisablesFetchByDefault()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // Vector 1: this.constructor.constructor & ({}).constructor.constructor & async Function constructor
        var escape1a = await repl.EvalAsync("return this.constructor.constructor('return process.version')();");
        Assert.False(escape1a.Ok);
        Assert.NotNull(escape1a.Error);

        var escape1b = await repl.EvalAsync("return ({}).constructor.constructor('return process.version')();");
        Assert.False(escape1b.Ok);
        Assert.Contains("Code generation", escape1b.Error ?? "", StringComparison.OrdinalIgnoreCase);

        var escape1c = await repl.EvalAsync("return (async () => {}).constructor('return process.version')();");
        Assert.False(escape1c.Ok);
        Assert.Contains("Code generation", escape1c.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // Vector 2: setTimeout returns opaque primitive number & .constructor.constructor is blocked
        var timerCheck = await repl.EvalAsync("""
const t = setTimeout(() => {}, 10000);
const timerType = typeof t;
clearTimeout(t);
let blockedMsg = "";
try {
  t.constructor.constructor("return process.version")();
} catch (e) {
  blockedMsg = String(e);
}
return { timerType, blockedMsg };
""");
        Assert.True(timerCheck.Ok, timerCheck.Error);
        var timerObj = JsonNode.Parse(timerCheck.Value!)!.AsObject();
        Assert.Equal("number", timerObj["timerType"]?.GetValue<string>());
        Assert.Contains("Code generation", timerObj["blockedMsg"]?.GetValue<string>() ?? "", StringComparison.OrdinalIgnoreCase);

        // Vector 3: setTimeout(null) throws VM-realm TypeError (not host-realm Error)
        var setTimeoutErrEscape = await repl.EvalAsync("""
try {
  setTimeout(null);
  return "unexpected_no_error";
} catch (e) {
  return e.constructor.constructor("return process")();
}
""");
        Assert.False(setTimeoutErrEscape.Ok);
        Assert.Contains("Code generation", setTimeoutErrEscape.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // Vector 4: Failed RPC throws VM-realm Error (not host-realm Error)
        var rpcErrEscape = await repl.EvalAsync("""
try {
  await sky.get_window({});
  return "unexpected_no_error";
} catch (e) {
  return e.constructor.constructor("return process")();
}
""");
        Assert.False(rpcErrEscape.Ok);
        Assert.Contains("Code generation", rpcErrEscape.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // Vector 5: Symbol.for('nodejs.util.inspect.custom') trap is NEVER invoked by write() or return
        var inspectTrap = await repl.EvalAsync("""
globalThis.inspectTrapHit = false;
const evil = {
  label: "safe",
  [Symbol.for("nodejs.util.inspect.custom")]() {
    globalThis.inspectTrapHit = true;
    return "TRAP_TRIGGERED";
  }
};
evil.self = evil;
write(evil);
return evil;
""");
        Assert.True(inspectTrap.Ok, inspectTrap.Error);
        Assert.DoesNotContain("TRAP_TRIGGERED", inspectTrap.Output);
        Assert.Contains("[Circular]", inspectTrap.Output);
        Assert.DoesNotContain("TRAP_TRIGGERED", inspectTrap.Value ?? "");
        Assert.Contains("[Circular]", inspectTrap.Value ?? "");

        var trapFlag = await repl.EvalAsync("return globalThis.inspectTrapHit;");
        Assert.True(trapFlag.Ok, trapFlag.Error);
        Assert.Equal("false", trapFlag.Value);

        // Vector 6: fetch is undefined by default
        var fetchCheck = await repl.EvalAsync("return typeof fetch;");
        Assert.True(fetchCheck.Ok, fetchCheck.Error);
        Assert.Equal("undefined", fetchCheck.Value);
    }

    [Fact]
    public async Task ReplPrimordialPoisoningAndToctouGettersCannotLeakHostErrorsOrPolluteHost()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        Directory.CreateDirectory(ScreenCapture.TempDir);
        string validPng = Path.Combine(ScreenCapture.TempDir, $"test_toctou_{Guid.NewGuid():N}.png");
        File.WriteAllBytes(validPng, MinimalValidPngHeader);

        try
        {
            // 1. Exact P0 repro #1: poisoning Array.prototype.join to return Object.create(null)
            //    during write("x") MUST NOT throw a host-realm TypeError or leak host prototypes.
            var writePoisonRes = await repl.EvalAsync("""
const origJoin = Array.prototype.join;
const origPush = Array.prototype.push;
const origSetAdd = Set.prototype.add;
const origSetHas = Set.prototype.has;
const origSetDelete = Set.prototype.delete;
const origMapGet = Map.prototype.get;
const origMapSet = Map.prototype.set;
const origMapForEach = Map.prototype.forEach;
const origToLower = String.prototype.toLowerCase;
const origObjToString = Object.prototype.toString;
let caught = null;
try {
  Array.prototype.join = () => Object.create(null);
  Array.prototype.push = () => { throw new Error("poisoned push"); };
  Set.prototype.add = () => { throw new Error("poisoned set.add"); };
  Set.prototype.has = () => { throw new Error("poisoned set.has"); };
  Set.prototype.delete = () => { throw new Error("poisoned set.delete"); };
  Map.prototype.get = () => { throw new Error("poisoned map.get"); };
  Map.prototype.set = () => { throw new Error("poisoned map.set"); };
  Map.prototype.forEach = () => { throw new Error("poisoned map.forEach"); };
  String.prototype.toLowerCase = () => Object.create(null);
  Object.prototype.toString = () => Object.create(null);

  write("x");
  console.warn("y");
} catch (e) {
  caught = e;
} finally {
  Array.prototype.join = origJoin;
  Array.prototype.push = origPush;
  Set.prototype.add = origSetAdd;
  Set.prototype.has = origSetHas;
  Set.prototype.delete = origSetDelete;
  Map.prototype.get = origMapGet;
  Map.prototype.set = origMapSet;
  Map.prototype.forEach = origMapForEach;
  String.prototype.toLowerCase = origToLower;
  Object.prototype.toString = origObjToString;
}
return { caught: caught === null ? null : String(caught), ok: caught === null };
""");
            Assert.True(writePoisonRes.Ok, writePoisonRes.Error);
            Assert.Contains("x", writePoisonRes.Output);
            Assert.Contains("[warn] y", writePoisonRes.Output);
            var wpObj = JsonNode.Parse(writePoisonRes.Value!)!.AsObject();
            Assert.True(wpObj["ok"]?.GetValue<bool>());
            Assert.Null(wpObj["caught"]);

            // 2. Poisoning Array.prototype.join & Set/Map prototypes during return-value formatting
            //    (formatFallback on circular object, Map, Set, Array) MUST NOT throw or crash worker.
            var returnPoisonRes = await repl.EvalAsync("""
globalThis.__origJoin = Array.prototype.join;
globalThis.__origPush = Array.prototype.push;
globalThis.__origMapForEach = Map.prototype.forEach;
globalThis.__origSetForEach = Set.prototype.forEach;
globalThis.__origPromiseThen = Promise.prototype.then;
Array.prototype.join = () => Object.create(null);
Array.prototype.push = () => { throw new Error("poisoned push"); };
Map.prototype.forEach = () => { throw new Error("poisoned map.forEach"); };
Set.prototype.forEach = () => { throw new Error("poisoned set.forEach"); };
Promise.prototype.then = () => { throw new Error("poisoned promise.then"); };

const cyc = { tag: "formatted_ok", m: new Map([["k", 1]]), s: new Set([2, 3]) };
cyc.self = cyc;
return cyc;
""");
            Assert.True(returnPoisonRes.Ok, returnPoisonRes.Error);
            Assert.Contains("formatted_ok", returnPoisonRes.Value ?? "");
            Assert.Contains("[Circular]", returnPoisonRes.Value ?? "");
            Assert.Contains("Map(1)", returnPoisonRes.Value ?? "");
            Assert.Contains("Set(2)", returnPoisonRes.Value ?? "");

            // Restore prototypes in next eval and confirm worker stayed completely alive.
            var restoreRes = await repl.EvalAsync("""
Array.prototype.join = globalThis.__origJoin;
Array.prototype.push = globalThis.__origPush;
Map.prototype.forEach = globalThis.__origMapForEach;
Set.prototype.forEach = globalThis.__origSetForEach;
Promise.prototype.then = globalThis.__origPromiseThen;
return "worker_alive";
""");
            Assert.True(restoreRes.Ok, restoreRes.Error);
            Assert.Equal("worker_alive", restoreRes.Value);

            // 3. emitImage TOCTOU getter attack: property must be read ONCE into a local variable
            //    and non-string returns must never cross into host String() coercion.
            string jsToctou = $$"""
let pathReads = 0;
const toctouTarget = {
  get path() {
    pathReads++;
    return pathReads === 1 ? {{System.Text.Json.JsonSerializer.Serialize(validPng)}} : Object.create(null);
  }
};
let nullProtoCaught = null;
try {
  emitImage(toctouTarget);
  emitImage({ get path() { return Object.create(null); } });
  emitImage({ get screenshot_id() { return Object.create(null); } });
} catch (e) {
  nullProtoCaught = e;
}
return { pathReads, noError: nullProtoCaught === null };
""";
            var toctouRes = await repl.EvalAsync(jsToctou);
            Assert.True(toctouRes.Ok, toctouRes.Error);
            var toctouObj = JsonNode.Parse(toctouRes.Value!)!.AsObject();
            Assert.Equal(1, toctouObj["pathReads"]?.GetValue<int>());
            Assert.True(toctouObj["noError"]?.GetValue<bool>());
            Assert.Single(toctouRes.ImagePaths);
            Assert.Equal(Path.GetFullPath(validPng), toctouRes.ImagePaths[0]);
        }
        finally
        {
            try { if (File.Exists(validPng)) File.Delete(validPng); } catch { }
        }
    }

    [Fact]
    public void ValidateLocalImageFileRejectsUnsafePathsFakeMagicBytesAndOversizedFiles()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"agy_emit_val_{Guid.NewGuid():N}");
        string allowedDir = Path.Combine(testRoot, "allowed");
        Directory.CreateDirectory(allowedDir);

        try
        {
            // Valid PNG & JPEG inside allowedDir
            string validPng = Path.Combine(allowedDir, "ok.png");
            string validJpg = Path.Combine(allowedDir, "ok.jpg");
            File.WriteAllBytes(validPng, MinimalValidPngHeader);
            File.WriteAllBytes(validJpg, MinimalValidJpegHeader);

            Assert.True(JsReplHost.ValidateLocalImageFile(validPng, allowedDir, out string? resolvedPng, out string? errPng), errPng);
            Assert.Equal(Path.GetFullPath(validPng), resolvedPng);

            Assert.True(JsReplHost.ValidateLocalImageFile(validJpg, allowedDir, out string? resolvedJpg, out string? errJpg), errJpg);
            Assert.Equal(Path.GetFullPath(validJpg), resolvedJpg);

            // Reject UNC & device paths
            Assert.False(JsReplHost.ValidateLocalImageFile(@"\\evil\share\a.png", allowedDir, out _, out string? uncErr));
            Assert.Contains("UNC", uncErr ?? "", StringComparison.OrdinalIgnoreCase);

            Assert.False(JsReplHost.ValidateLocalImageFile("//evil/share/a.png", allowedDir, out _, out _));
            Assert.False(JsReplHost.ValidateLocalImageFile(@"\\.\NUL", allowedDir, out _, out _));

            // Reject '..' traversal even if target outside allowedDir is a valid PNG
            string outsidePng = Path.Combine(testRoot, "outside.png");
            File.WriteAllBytes(outsidePng, MinimalValidPngHeader);
            string traversalPath = Path.Combine(allowedDir, "..", "outside.png");
            Assert.False(JsReplHost.ValidateLocalImageFile(traversalPath, allowedDir, out _, out string? travErr));
            Assert.Contains("outside", travErr ?? "", StringComparison.OrdinalIgnoreCase);

            // Reject non-TempDir OS file (C:\Windows\win.ini)
            string winIni = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini");
            Assert.False(JsReplHost.ValidateLocalImageFile(winIni, allowedDir, out _, out _));

            // Reject NTFS ADS
            Assert.False(JsReplHost.ValidateLocalImageFile(validPng + ":secret", allowedDir, out _, out _));

            // Reject fake PNG magic bytes inside allowedDir
            string fakePng = Path.Combine(allowedDir, "fake.png");
            File.WriteAllText(fakePng, "This is plain text pretending to be a PNG.");
            Assert.False(JsReplHost.ValidateLocalImageFile(fakePng, allowedDir, out _, out string? magicErr));
            Assert.Contains("PNG or JPEG", magicErr ?? "", StringComparison.OrdinalIgnoreCase);

            // Reject > 10 MB file even with valid PNG magic bytes
            string hugePng = Path.Combine(allowedDir, "huge.png");
            using (var fs = new FileStream(hugePng, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(MinimalValidPngHeader, 0, MinimalValidPngHeader.Length);
                fs.SetLength(JsReplHost.MaxEmitImageBytes + 16);
            }
            Assert.False(JsReplHost.ValidateLocalImageFile(hugePng, allowedDir, out _, out string? sizeErr));
            Assert.Contains("exceeding", sizeErr ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try
            {
                if (Directory.Exists(testRoot))
                    Directory.Delete(testRoot, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task LiveEmitImageRejectsUnsafeTargetsAndCapsMaxImagesPerEval()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        Directory.CreateDirectory(ScreenCapture.TempDir);
        var createdFiles = new List<string>();

        try
        {
            string fakePng = Path.Combine(ScreenCapture.TempDir, $"test_fake_{Guid.NewGuid():N}.png");
            File.WriteAllText(fakePng, "not a real png");
            createdFiles.Add(fakePng);

            string hugePng = Path.Combine(ScreenCapture.TempDir, $"test_huge_{Guid.NewGuid():N}.png");
            using (var fs = new FileStream(hugePng, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(MinimalValidPngHeader, 0, MinimalValidPngHeader.Length);
                fs.SetLength(JsReplHost.MaxEmitImageBytes + 32);
            }
            createdFiles.Add(hugePng);

            // 1. All unsafe emitImage targets must be rejected with warnings and zero emitted images.
            string jsUnsafe = $$"""
emitImage("\\\\evil\\share\\a.png");
emitImage("C:\\Windows\\win.ini");
emitImage({{System.Text.Json.JsonSerializer.Serialize(Path.Combine(ScreenCapture.TempDir, "..", "escape.png"))}});
emitImage({{System.Text.Json.JsonSerializer.Serialize(fakePng)}});
emitImage({{System.Text.Json.JsonSerializer.Serialize(hugePng)}});
return "checked_unsafe";
""";
            var unsafeRes = await repl.EvalAsync(jsUnsafe);
            Assert.True(unsafeRes.Ok, unsafeRes.Error);
            Assert.Empty(unsafeRes.ImagePaths);
            Assert.Contains("[emitImage warning]", unsafeRes.Output);

            // 2. Emitting 8 valid PNGs inside TempDir must cap strictly at MaxEmittedImagesPerEval (6).
            var validPaths = new List<string>();
            for (int i = 0; i < JsReplHost.MaxEmittedImagesPerEval + 2; i++)
            {
                string p = Path.Combine(ScreenCapture.TempDir, $"test_ok_{i}_{Guid.NewGuid():N}.png");
                File.WriteAllBytes(p, MinimalValidPngHeader);
                createdFiles.Add(p);
                validPaths.Add(p);
            }

            string jsCap = string.Join("\n", validPaths.Select(p => $"emitImage({System.Text.Json.JsonSerializer.Serialize(p)});")) + "\nreturn 'capped';";
            var capRes = await repl.EvalAsync(jsCap);
            Assert.True(capRes.Ok, capRes.Error);
            Assert.Equal(JsReplHost.MaxEmittedImagesPerEval, capRes.ImagePaths.Count);
            Assert.Contains("[emitImage warning]", capRes.Output);
            Assert.Contains($"Maximum of {JsReplHost.MaxEmittedImagesPerEval}", capRes.Output);
        }
        finally
        {
            foreach (var f in createdFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }

    [Fact]
    public async Task SkyBridgeNormalizesWindowInfoAndHandlesNullScreenshotArg()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // 1. normalizeWindowArg with WindowInfo ({ id: 123, app: "notepad" }) must pass window_id: 123
        var winInfoRes = await repl.EvalAsync("""
try {
  await sky.get_window({ id: 123, app: "notepad" });
  return "unexpected_ok";
} catch (e) {
  return e.message;
}
""");
        Assert.True(winInfoRes.Ok, winInfoRes.Error);
        Assert.Contains("Window 123", winInfoRes.Value ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Missing 'window_id'", winInfoRes.Value ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. AppInfo with string id must NOT be coerced into numeric window_id
        var appInfoRes = await repl.EvalAsync("""
try {
  await sky.get_window({ id: "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App", app: "notepad" });
  return "unexpected_ok";
} catch (e) {
  return e.message;
}
""");
        Assert.True(appInfoRes.Ok, appInfoRes.Error);
        Assert.Contains("Missing 'window_id'", appInfoRes.Value ?? "", StringComparison.OrdinalIgnoreCase);

        // 3. sky.release_all_inputs() works cleanly via worker.mjs -> JsReplHost
        var releaseRes = await repl.EvalAsync("return await sky.release_all_inputs(false);");
        Assert.True(releaseRes.Ok, releaseRes.Error);
        var relObj = JsonNode.Parse(releaseRes.Value!)!.AsObject();
        Assert.Equal("ok", relObj["status"]?.GetValue<string>());

        // 4. sky.screenshot(null) must never throw a JS TypeError or .NET NullReferenceException
        var shotRes = await repl.EvalAsync("""
const res = await sky.screenshot(null);
return {
  hasScreenshot: Boolean(res && res.screenshot && typeof res.screenshot.id === "string" && res.screenshot.id.length > 0),
  hasMonitors: Array.isArray(res && res.monitors)
};
""");
        if (shotRes.Ok)
        {
            var obj = JsonNode.Parse(shotRes.Value!)!.AsObject();
            Assert.True(obj["hasScreenshot"]?.GetValue<bool>());
            Assert.True(obj["hasMonitors"]?.GetValue<bool>());
        }
        else
        {
            // Headless / locked CI desktop may reject CopyFromScreen, but never with a null-ref / TypeError.
            string err = shotRes.Error ?? "";
            Assert.DoesNotContain("TypeError", err, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cannot read properties of null", err, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("NullReferenceException", err, StringComparison.OrdinalIgnoreCase);
        }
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
    public async Task RealWorkerHandlesBackgroundErrorsOnStderrWithoutCrashingOrDeadlocking()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // Schedule background timer throws & unhandled rejection on the REAL repl/worker.mjs
        // after eval completes so reportBackgroundError writes bursts to worker stderr.
        var r1 = await repl.EvalAsync("""
globalThis.survivedToken = "intact_state";
for (let i = 0; i < 20; i++) {
  setTimeout(() => { throw new Error("bg_err_" + i + "_" + "X".repeat(300)); }, 15 + i);
}
setTimeout(() => { Promise.reject(new Error("detached_rejection_err")); }, 20);
return "scheduled";
""");
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal("scheduled", r1.Value);

        await Task.Delay(180);

        // Worker must remain alive, responsive, non-deadlocked, and retain globalThis state.
        var r2 = await repl.EvalAsync("return globalThis.survivedToken;");
        Assert.True(r2.Ok, r2.Error);
        Assert.Equal("intact_state", r2.Value);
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

    [Fact]
    public async Task SkyBridgeDoesNotAutoEmitImagesByDefaultAndEmitsWhenOptedIn()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var defaultRes = await repl.EvalAsync("""
const res = await sky.screenshot(null);
return { id: res && res.screenshot ? res.screenshot.id : "" };
""");
        if (defaultRes.Ok)
        {
            Assert.Empty(defaultRes.ImagePaths);

            var optInRes = await repl.EvalAsync("""
const res = await sky.screenshot({ emit: true });
return { id: res && res.screenshot ? res.screenshot.id : "" };
""");
            Assert.True(optInRes.Ok, optInRes.Error);
            Assert.Single(optInRes.ImagePaths);
        }

        // Deterministic opt-in emitImage() check independent of desktop session availability.
        Directory.CreateDirectory(ScreenCapture.TempDir);
        string validPng = Path.Combine(ScreenCapture.TempDir, $"test_optin_{Guid.NewGuid():N}.png");
        File.WriteAllBytes(validPng, MinimalValidPngHeader);
        try
        {
            var explicitEmit = await repl.EvalAsync($"emitImage({System.Text.Json.JsonSerializer.Serialize(validPng)}); return 'ok';");
            Assert.True(explicitEmit.Ok, explicitEmit.Error);
            Assert.Single(explicitEmit.ImagePaths);
            Assert.Equal(Path.GetFullPath(validPng), explicitEmit.ImagePaths[0]);
        }
        finally
        {
            try { if (File.Exists(validPng)) File.Delete(validPng); } catch { }
        }
    }

    [Fact]
    public async Task ReplCapsOversizedOutputAndReturnValueWithHeadTailAndWarnings()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var res = await repl.EvalAsync("""
write("HEAD_MARKER_" + "A".repeat(40000) + "_TAIL_MARKER");
return "VAL_HEAD_" + "B".repeat(30000) + "_VAL_TAIL";
""");

        Assert.True(res.Ok, res.Error);
        Assert.True(res.OutputTruncated);
        Assert.True(res.ValueTruncated);
        Assert.True(res.Output.Length <= JsReplHost.MaxOutputCharsPerEval,
            $"Output exceeded cap: {res.Output.Length} > {JsReplHost.MaxOutputCharsPerEval}");
        Assert.NotNull(res.Value);
        Assert.True(res.Value!.Length <= JsReplHost.MaxReturnValueCharsPerEval,
            $"Value exceeded cap: {res.Value.Length} > {JsReplHost.MaxReturnValueCharsPerEval}");

        Assert.Contains("HEAD_MARKER_", res.Output);
        Assert.Contains("_TAIL_MARKER", res.Output);
        Assert.Contains("truncated", res.Output, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("VAL_HEAD_", res.Value);
        Assert.Contains("_VAL_TAIL", res.Value);
        Assert.Contains("truncated", res.Value, StringComparison.OrdinalIgnoreCase);

        Assert.True(res.Warnings.Count >= 2);
    }

    [Fact]
    public void ResolveNodeExecutablePathIgnoresRelativePathEntriesAndHonorsEnvOverride()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agy_node_resolve_{Guid.NewGuid():N}");
        string fakePathDir = Path.Combine(tempRoot, "path_node");
        string overrideDir = Path.Combine(tempRoot, "override_node");
        Directory.CreateDirectory(fakePathDir);
        Directory.CreateDirectory(overrideDir);

        string pathNodeExe = Path.Combine(fakePathDir, "node.exe");
        string overrideNodeExe = Path.Combine(overrideDir, "node.exe");
        string nonExeFile = Path.Combine(overrideDir, "node.cmd");
        File.WriteAllBytes(pathNodeExe, Array.Empty<byte>());
        File.WriteAllBytes(overrideNodeExe, Array.Empty<byte>());
        File.WriteAllText(nonExeFile, "@echo off\n");

        try
        {
            // Relative PATH entries ('.', '.\', 'relative_dir') must be skipped in favor of absolute PATH entry.
            string resolvedFromPath = JsReplHost.ResolveNodeExecutablePath(
                envOverride: "",
                pathEnv: $".;.\\;relative_dir;\\\\server\\share;{fakePathDir}",
                allowWellKnownFallback: false);
            Assert.Equal(Path.GetFullPath(pathNodeExe), resolvedFromPath);

            // Explicit absolute .exe override wins over PATH.
            string resolvedFromEnv = JsReplHost.ResolveNodeExecutablePath(
                envOverride: overrideNodeExe,
                pathEnv: fakePathDir,
                allowWellKnownFallback: false);
            Assert.Equal(Path.GetFullPath(overrideNodeExe), resolvedFromEnv);

            // Invalid COMPUTER_JS_NODE values must fail closed (never silently fall back to PATH).
            Assert.Throws<InvalidOperationException>(() =>
                JsReplHost.ResolveNodeExecutablePath(envOverride: "node.exe", pathEnv: fakePathDir, allowWellKnownFallback: false));
            Assert.Throws<InvalidOperationException>(() =>
                JsReplHost.ResolveNodeExecutablePath(envOverride: @"\\server\share\node.exe", pathEnv: fakePathDir, allowWellKnownFallback: false));
            Assert.Throws<InvalidOperationException>(() =>
                JsReplHost.ResolveNodeExecutablePath(envOverride: nonExeFile, pathEnv: fakePathDir, allowWellKnownFallback: false));
            Assert.Throws<FileNotFoundException>(() =>
                JsReplHost.ResolveNodeExecutablePath(envOverride: Path.Combine(overrideDir, "missing_node.exe"), pathEnv: fakePathDir, allowWellKnownFallback: false));

            // Empty / relative-only PATH with no fallback fails clearly.
            Assert.Throws<InvalidOperationException>(() =>
                JsReplHost.ResolveNodeExecutablePath(envOverride: "", pathEnv: ".;.\\;rel_only", allowWellKnownFallback: false));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveReplBlocksDynamicImportRealmLeakAndWrapperBreakout()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // 1. Dynamic import() must throw a VM-realm TypeError (never leak host-realm Error or prototype).
        var impRes = await repl.EvalAsync("""
            try {
                await import("node:fs");
                return { escaped: true };
            } catch (e) {
                const protoSame = Object.getPrototypeOf(Object.getPrototypeOf(e)) === Error.prototype;
                return {
                    escaped: false,
                    name: e.name,
                    sameRealmTypeError: e instanceof TypeError,
                    protoSame,
                    msg: String(e.message)
                };
            }
            """, timeoutMs: 15000);
        Assert.True(impRes.Ok, impRes.Error);
        Assert.Contains("\"escaped\": false", impRes.Value ?? "");
        Assert.Contains("\"sameRealmTypeError\": true", impRes.Value ?? "");
        Assert.Contains("\"protoSame\": true", impRes.Value ?? "");

        // 2. Wrapper syntax breakout attempts must fail compilation with SyntaxError without mutating globalThis.
        string[] breakouts =
        {
            "}); globalThis.PWN_BREAKOUT = 1; (async () => {",
            "}}); globalThis.PWN_BREAKOUT = 2; (async function () {{",
            "}}); globalThis.PWN_BREAKOUT = 3; if (false) {{",
            "}}); globalThis.PWN_BREAKOUT = 4; /*",
            "}}); globalThis.PWN_BREAKOUT = 5; //"
        };
        foreach (string payload in breakouts)
        {
            var res = await repl.EvalAsync(payload, timeoutMs: 10000);
            Assert.False(res.Ok, $"Expected breakout payload to be rejected: {payload}");
            Assert.Contains("SyntaxError", res.Error ?? "", StringComparison.OrdinalIgnoreCase);
        }

        var checkPwn = await repl.EvalAsync("return typeof globalThis.PWN_BREAKOUT;", timeoutMs: 10000);
        Assert.True(checkPwn.Ok, checkPwn.Error);
        Assert.Equal("undefined", checkPwn.Value);
    }

    [Fact]
    public async Task LiveReplIsolatesPriorCellTimerErrorsAndEnforcesTimerCap()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // Cell 1 schedules a timer that throws after Cell 1 has finished and while Cell 2 is running.
        var cell1 = await repl.EvalAsync("""
            setTimeout(() => { throw new Error("PRIOR_CELL_TIMER_BOOM"); }, 80);
            return "cell1_done";
            """, timeoutMs: 10000);
        Assert.True(cell1.Ok, cell1.Error);

        // Cell 2 waits past the timer fire time; foreign-cell timer error must NOT abort Cell 2.
        var cell2 = await repl.EvalAsync("""
            await sleep(220);
            return "cell2_survived";
            """, timeoutMs: 10000);
        Assert.True(cell2.Ok, cell2.Error);
        Assert.Equal("cell2_survived", cell2.Value);

        // Timer cap (256) must reject excessive scheduling cleanly.
        var capRes = await repl.EvalAsync("""
            const ids = [];
            try {
                for (let i = 0; i < 270; i++) {
                    ids.push(setTimeout(() => {}, 60000));
                }
                return "UNEXPECTED_SUCCESS";
            } catch (e) {
                for (const id of ids) clearTimeout(id);
                return "CAPPED:" + e.message;
            }
            """, timeoutMs: 10000);
        Assert.True(capRes.Ok, capRes.Error);
        Assert.Contains("CAPPED:Too many active timers", capRes.Value ?? "");
    }

    [Fact]
    public async Task LiveReplRequiresCoordinatesForScrollAndDragRpc()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        var scrollRes = await repl.EvalAsync("""
            try {
                await sky.scroll({ scroll_y: 120 });
                return "NO_ERROR";
            } catch (e) {
                return "ERR:" + e.message;
            }
            """, timeoutMs: 10000);
        Assert.True(scrollRes.Ok, scrollRes.Error);
        Assert.Contains("Missing 'x'", scrollRes.Value ?? "");

        var dragRes = await repl.EvalAsync("""
            try {
                await sky.drag({ from_x: 10, from_y: 20 });
                return "NO_ERROR";
            } catch (e) {
                return "ERR:" + e.message;
            }
            """, timeoutMs: 10000);
        Assert.True(dragRes.Ok, dragRes.Error);
        Assert.Contains("Missing 'to_x'", dragRes.Value ?? "");
    }

    [Fact]
    public async Task LiveReplFetchBlocksLoopbackByDefaultAndAllowsWithPrivateOptIn()
    {
        string? prevAllowFetch = Environment.GetEnvironmentVariable("COMPUTER_JS_ALLOW_FETCH");
        string? prevAllowPrivate = Environment.GetEnvironmentVariable("COMPUTER_JS_ALLOW_PRIVATE_FETCH");

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.Token.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    byte[] reqBuf = new byte[1024];
                    int read = await stream.ReadAsync(reqBuf, serverCts.Token).ConfigureAwait(false);
                    string reqText = System.Text.Encoding.ASCII.GetString(reqBuf, 0, read);
                    if (reqText.StartsWith("GET /huge ", StringComparison.Ordinal))
                    {
                        byte[] hdrBytes = System.Text.Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(hdrBytes, serverCts.Token).ConfigureAwait(false);
                        byte[] chunk = new byte[64 * 1024];
                        Array.Fill(chunk, (byte)'A');
                        // Stream > 10 MB without Content-Length to exercise streaming cap
                        for (int i = 0; i < 170; i++)
                        {
                            await stream.WriteAsync(chunk, serverCts.Token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        byte[] body = System.Text.Encoding.UTF8.GetBytes("HELLO_LOCAL_LOOPBACK");
                        string headers = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        byte[] hdrBytes = System.Text.Encoding.ASCII.GetBytes(headers);
                        await stream.WriteAsync(hdrBytes, serverCts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(body, serverCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        });

        try
        {
            // Case 1: COMPUTER_JS_ALLOW_FETCH=1 without COMPUTER_JS_ALLOW_PRIVATE_FETCH must block 127.0.0.1.
            Environment.SetEnvironmentVariable("COMPUTER_JS_ALLOW_FETCH", "1");
            Environment.SetEnvironmentVariable("COMPUTER_JS_ALLOW_PRIVATE_FETCH", null);
            using (var svc1 = new ComputerUseService())
            using (var repl1 = new JsReplHost(svc1))
            {
                var blocked = await repl1.EvalAsync($$"""
                    try {
                        await fetch("http://127.0.0.1:{{port}}/test");
                        return "ALLOWED";
                    } catch (e) {
                        return "BLOCKED:" + e.message;
                    }
                    """, timeoutMs: 15000);
                Assert.True(blocked.Ok, blocked.Error);
                Assert.Contains("BLOCKED:", blocked.Value ?? "");
                Assert.Contains("COMPUTER_JS_ALLOW_PRIVATE_FETCH=1", blocked.Value ?? "");
            }

            // Case 2: With COMPUTER_JS_ALLOW_PRIVATE_FETCH=1, loopback fetch succeeds and >10MB streaming response is rejected.
            Environment.SetEnvironmentVariable("COMPUTER_JS_ALLOW_PRIVATE_FETCH", "1");
            using (var svc2 = new ComputerUseService())
            using (var repl2 = new JsReplHost(svc2))
            {
                var allowed = await repl2.EvalAsync($$"""
                    const r = await fetch("http://127.0.0.1:{{port}}/test");
                    return await r.text();
                    """, timeoutMs: 15000);
                Assert.True(allowed.Ok, allowed.Error);
                Assert.Equal("HELLO_LOCAL_LOOPBACK", allowed.Value);

                var huge = await repl2.EvalAsync($$"""
                    try {
                        await fetch("http://127.0.0.1:{{port}}/huge");
                        return "HUGE_ALLOWED";
                    } catch (e) {
                        return "HUGE_BLOCKED:" + e.message;
                    }
                    """, timeoutMs: 15000);
                Assert.True(huge.Ok, huge.Error);
                Assert.Contains("HUGE_BLOCKED:", huge.Value ?? "");
                Assert.Contains("exceeded maximum allowed size", huge.Value ?? "", StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            Environment.SetEnvironmentVariable("COMPUTER_JS_ALLOW_FETCH", prevAllowFetch);
            Environment.SetEnvironmentVariable("COMPUTER_JS_ALLOW_PRIVATE_FETCH", prevAllowPrivate);
        }
    }

    private static int FindUnusedPid()
    {
        for (int candidate = 9_999_000; candidate < 9_999_999; candidate += 4)
        {
            try
            {
                using var p = Process.GetProcessById(candidate);
            }
            catch (ArgumentException)
            {
                return candidate;
            }
            catch
            {
                // Access denied means PID exists; try next.
            }
        }
        return 9_999_996;
    }
}
