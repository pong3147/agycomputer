using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ComputerUseServer;

public sealed class JsEvalResult
{
    public bool Ok { get; set; }
    public string Output { get; set; } = "";
    public string? Value { get; set; }
    public string? Error { get; set; }
    public List<string> ImagePaths { get; set; } = new();
}

/// <summary>
/// Manages a persistent Node.js JavaScript REPL worker (ChatGPT node_repl / cua_repl pattern)
/// with live RPC bindings into ComputerUseService (globalThis.sky) and inline image emission.
/// </summary>
public sealed class JsReplHost : IDisposable
{
    private readonly ComputerUseService _svc;
    private readonly string _workerPath;
    private readonly SemaphoreSlim _evalLock = new(1, 1);
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderrTail = new();
    private const int MaxStderrTailLines = 100;

    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private int _evalSeq;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public JsReplHost(ComputerUseService svc) : this(svc, null)
    {
    }

    internal JsReplHost(ComputerUseService svc, string? workerPathOverride)
    {
        _svc = svc;
        if (!string.IsNullOrWhiteSpace(workerPathOverride))
        {
            _workerPath = Path.GetFullPath(workerPathOverride);
        }
        else
        {
            string exeDir = AppContext.BaseDirectory;
            string candidate1 = Path.GetFullPath(Path.Combine(exeDir, "..", "repl", "worker.mjs"));
            string candidate2 = Path.GetFullPath(Path.Combine(exeDir, "repl", "worker.mjs"));
            if (File.Exists(candidate1))
            {
                _workerPath = candidate1;
            }
            else if (File.Exists(candidate2))
            {
                _workerPath = candidate2;
            }
            else
            {
                string? found = null;
                var dir = new DirectoryInfo(exeDir);
                for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
                {
                    string probe = Path.Combine(dir.FullName, "repl", "worker.mjs");
                    if (File.Exists(probe))
                    {
                        found = probe;
                        break;
                    }
                }
                _workerPath = found ?? candidate1;
            }
        }
    }

    private void AppendStderrLine(string line)
    {
        lock (_stderrLock)
        {
            _stderrTail.Enqueue(line);
            while (_stderrTail.Count > MaxStderrTailLines)
                _stderrTail.Dequeue();
        }
    }

    private string GetStderrTail()
    {
        lock (_stderrLock)
        {
            return _stderrTail.Count == 0 ? "" : string.Join("\n", _stderrTail);
        }
    }

    private void ClearStderrTail()
    {
        lock (_stderrLock)
        {
            _stderrTail.Clear();
        }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (_proc != null && !_proc.HasExited) return;

        if (!File.Exists(_workerPath))
            throw new FileNotFoundException($"JS REPL worker script not found at '{_workerPath}'.");

        ClearStderrTail();

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            Arguments = $"\"{_workerPath}\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Node.js worker process.");
        _proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) AppendStderrLine(e.Data);
        };
        _proc.BeginErrorReadLine();

        _stdin = _proc.StandardInput;
        _stdout = _proc.StandardOutput;

        using var startTimeoutCts = new CancellationTokenSource(10000);
        using var linkedStartCts = CancellationTokenSource.CreateLinkedTokenSource(startTimeoutCts.Token, ct);

        string? readyLine;
        try
        {
            readyLine = await _stdout.ReadLineAsync(linkedStartCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            string err = GetStderrTail();
            Reset();
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Node.js JS REPL timed out waiting for ready banner. {err}".Trim());
        }

        if (readyLine == null)
        {
            string err = GetStderrTail();
            Reset();
            throw new InvalidOperationException($"Node.js JS REPL failed to initialize: {err}".Trim());
        }
    }

    public void Reset()
    {
        try
        {
            if (_proc != null && !_proc.HasExited)
                _proc.Kill(entireProcessTree: true);
        }
        catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
        _stdin = null;
        _stdout = null;
        ClearStderrTail();
    }

    public async Task<JsEvalResult> EvalAsync(string code, int timeoutMs = 30000, CancellationToken ct = default)
    {
        await _evalLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureStartedAsync(ct).ConfigureAwait(false);
            int evalId = Interlocked.Increment(ref _evalSeq);
            var outputs = new List<string>();
            var imagePaths = new List<string>();

            var evalPayload = new JsonObject
            {
                ["type"] = "eval",
                ["id"] = evalId,
                ["code"] = code
            };
            await _stdin!.WriteLineAsync(evalPayload.ToJsonString(JsonOpts)).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(Math.Clamp(timeoutMs, 1000, 120000));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

            while (true)
            {
                string? line;
                try
                {
                    line = await _stdout!.ReadLineAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Reset();
                    return new JsEvalResult
                    {
                        Ok = false,
                        Output = string.Join("\n", outputs),
                        ImagePaths = imagePaths,
                        Error = ct.IsCancellationRequested
                            ? "JS cell cancelled. Worker was reset cleanly."
                            : $"JS cell timed out after {timeoutMs}ms. Worker was reset cleanly."
                    };
                }

                if (line == null)
                {
                    string stderr = GetStderrTail();
                    Reset();
                    return new JsEvalResult
                    {
                        Ok = false,
                        Output = string.Join("\n", outputs),
                        ImagePaths = imagePaths,
                        Error = $"JS REPL worker exited unexpectedly. {stderr}".Trim()
                    };
                }

                JsonNode? msg;
                try { msg = JsonNode.Parse(line); }
                catch { continue; }
                if (msg == null) continue;

                string? type = msg["type"]?.GetValue<string>();
                if (type == "write")
                {
                    string txt = msg["text"]?.GetValue<string>() ?? "";
                    outputs.Add(txt);
                }
                else if (type == "emit_image")
                {
                    string p = msg["path"]?.GetValue<string>() ?? "";
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && !imagePaths.Contains(p))
                        imagePaths.Add(p);
                }
                else if (type == "rpc")
                {
                    int reqId = msg["reqId"]?.GetValue<int>() ?? 0;
                    string method = msg["method"]?.GetValue<string>() ?? "";
                    var rpcArgs = msg["args"]?.AsObject() ?? new JsonObject();
                    try
                    {
                        await HandleRpcAsync(reqId, method, rpcArgs, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Reset();
                        return new JsEvalResult
                        {
                            Ok = false,
                            Output = string.Join("\n", outputs),
                            ImagePaths = imagePaths,
                            Error = ct.IsCancellationRequested
                                ? "JS cell cancelled during RPC. Worker was reset cleanly."
                                : $"JS cell timed out after {timeoutMs}ms during RPC '{method}'. Worker was reset cleanly."
                        };
                    }
                }
                else if (type == "eval_result")
                {
                    bool ok = msg["ok"]?.GetValue<bool>() ?? false;
                    return new JsEvalResult
                    {
                        Ok = ok,
                        Output = string.Join("\n", outputs),
                        Value = msg["value"]?.GetValue<string>(),
                        Error = msg["error"]?.GetValue<string>(),
                        ImagePaths = imagePaths
                    };
                }
            }
        }
        finally
        {
            _evalLock.Release();
        }
    }

    private async Task HandleRpcAsync(int reqId, string method, JsonObject args, CancellationToken ct)
    {
        JsonObject reply;
        try
        {
            object? result = await DispatchSkyRpcAsync(method, args, ct).ConfigureAwait(false);
            string serialized = JsonSerializer.Serialize(result, JsonOpts);
            reply = new JsonObject
            {
                ["type"] = "rpc_result",
                ["reqId"] = reqId,
                ["ok"] = true,
                ["result"] = JsonNode.Parse(serialized)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            reply = new JsonObject
            {
                ["type"] = "rpc_result",
                ["reqId"] = reqId,
                ["ok"] = false,
                ["error"] = ex.Message
            };
        }

        await _stdin!.WriteLineAsync(reply.ToJsonString(JsonOpts)).ConfigureAwait(false);
        await _stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<object?> DispatchSkyRpcAsync(string method, JsonObject args, CancellationToken ct)
    {
        switch (method)
        {
            case "list_apps":
                return _svc.Windows.ListApps(Str(args, "query"), Bool(args, "include_installed", true));

            case "launch_app":
            {
                var (ok, launchMethod, wins) = _svc.Windows.LaunchApp(
                    ReqStr(args, "app"), Str(args, "arguments"), Int(args, "wait_ms", 3000));
                return new { launched = ok, launchMethod, windows = wins };
            }

            case "list_windows":
                return _svc.Windows.ListWindows(Str(args, "query"), NullInt(args, "pid"), Bool(args, "include_minimized", true));

            case "get_window":
                return _svc.Windows.GetWindow(ReqLong(args, "window_id"));

            case "activate_window":
                return _svc.Windows.ActivateWindow(ReqLong(args, "window_id"));

            case "get_window_state":
                return await _svc.GetWindowStateAsync(
                    windowId: NullLong(args, "window_id"),
                    includeScreenshot: Bool(args, "include_screenshot", true),
                    includeText: Bool(args, "include_text", true),
                    includeOcr: Bool(args, "include_ocr", false),
                    annotate: Bool(args, "annotate", false),
                    maxElements: Int(args, "max_elements", 300),
                    maxWidth: Int(args, "max_width", 1440),
                    includePopups: Bool(args, "include_popups", true),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    format: Str(args, "format") ?? "png",
                    quality: Int(args, "quality", 85),
                    ct: ct).ConfigureAwait(false);

            case "inspect_region":
                return await _svc.InspectRegionAsync(
                    windowId: NullLong(args, "window_id"),
                    region: Str(args, "region"),
                    x: NullDbl(args, "x"),
                    y: NullDbl(args, "y"),
                    width: NullDbl(args, "width"),
                    height: NullDbl(args, "height"),
                    zoom: Dbl(args, "zoom", 2.0),
                    includeOcr: Bool(args, "include_ocr", true),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    format: Str(args, "format") ?? "png",
                    quality: Int(args, "quality", 85),
                    ct: ct).ConfigureAwait(false);

            case "click":
                return await _svc.ClickAsync(
                    windowId: NullLong(args, "window_id"),
                    elementIndex: NullInt(args, "element_index"),
                    x: NullDbl(args, "x"),
                    y: NullDbl(args, "y"),
                    screenshotId: Str(args, "screenshot_id"),
                    button: Str(args, "button") ?? "left",
                    clickCount: Int(args, "click_count", Int(args, "clicks", 1)),
                    modifiers: StrList(args, "modifiers"),
                    refresh: Str(args, "refresh") ?? "none",
                    settleMs: Int(args, "settle_ms", 180),
                    ct: ct).ConfigureAwait(false);

            case "set_value":
                return await _svc.SetValueAsync(
                    ReqLong(args, "window_id"), ReqInt(args, "element_index"), ReqStr(args, "value"),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "type_text":
                return await _svc.TypeTextAsync(
                    NullLong(args, "window_id"), ReqStr(args, "text"),
                    Str(args, "method") ?? "auto", Bool(args, "clear_first", false),
                    Bool(args, "press_enter", false), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "press_key":
                return await _svc.PressKeyAsync(
                    NullLong(args, "window_id"), Str(args, "key") ?? ReqStr(args, "keys"),
                    Int(args, "repeat", 1), Int(args, "hold_ms", 0), Bool(args, "scancode", false),
                    Int(args, "interval_ms", 45), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "hold_key":
                return await _svc.HoldKeyAsync(
                    NullLong(args, "window_id"), ReqStr(args, "key"),
                    Int(args, "duration_ms", 500), Bool(args, "scancode", true),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 150), ct).ConfigureAwait(false);

            case "mouse_relative":
                return await _svc.MouseRelativeAsync(
                    NullLong(args, "window_id"), Int(args, "dx", 0), Int(args, "dy", 0),
                    Int(args, "steps", 12), Int(args, "duration_ms", 180),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 150), ct).ConfigureAwait(false);

            case "scroll":
                return await _svc.ScrollAsync(
                    NullLong(args, "window_id"), Dbl(args, "x", 0), Dbl(args, "y", 0),
                    Int(args, "scroll_x", 0), Int(args, "scroll_y", 0),
                    Str(args, "screenshot_id"), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "drag":
                return await _svc.DragAsync(
                    NullLong(args, "window_id"), Dbl(args, "from_x", 0), Dbl(args, "from_y", 0),
                    Dbl(args, "to_x", 0), Dbl(args, "to_y", 0),
                    Str(args, "screenshot_id"), Str(args, "button") ?? "left",
                    Int(args, "duration_ms", 280), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "secondary_action":
                return await _svc.PerformSecondaryActionAsync(
                    ReqLong(args, "window_id"), ReqInt(args, "element_index"), ReqStr(args, "action"),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct).ConfigureAwait(false);

            case "sequence":
            {
                var steps = args["steps"]?.AsArray() ?? throw new ArgumentException("steps array required.");
                return await _svc.ExecuteSequenceAsync(
                    NullLong(args, "window_id"), steps, Bool(args, "scancode", true),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct).ConfigureAwait(false);
            }

            case "screenshot":
                return new
                {
                    screenshot = _svc.Capture.CaptureDesktop(
                        _svc.State, NullInt(args, "monitor_index"),
                        Bool(args, "grid", false), Bool(args, "cursor", true),
                        Int(args, "max_width", 1600), Str(args, "output_path"),
                        Str(args, "format") ?? "png", Int(args, "quality", 85)),
                    monitors = _svc.Capture.ListMonitors()
                };

            case "wait":
                return await _svc.WaitForAsync(
                    Int(args, "ms", 500),
                    Str(args, "wait_for_window_title"),
                    Int(args, "timeout_ms", 5000),
                    ct).ConfigureAwait(false);

            default:
                throw new ArgumentException($"Unknown sky RPC method: {method}");
        }
    }

    private static string? Str(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? n.GetValue<string>() : null;
    private static string ReqStr(JsonObject o, string k) => Str(o, k) ?? throw new ArgumentException($"Missing '{k}'");
    private static bool Bool(JsonObject o, string k, bool d) => o.TryGetPropertyValue(k, out var n) && n != null ? n.GetValue<bool>() : d;
    private static int Int(JsonObject o, string k, int d) => o.TryGetPropertyValue(k, out var n) && n != null ? Convert.ToInt32(n.GetValue<double>()) : d;
    private static int ReqInt(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? Convert.ToInt32(n.GetValue<double>()) : throw new ArgumentException($"Missing '{k}'");
    private static int? NullInt(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? Convert.ToInt32(n.GetValue<double>()) : null;
    private static long ReqLong(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? Convert.ToInt64(n.GetValue<double>()) : throw new ArgumentException($"Missing '{k}'");
    private static long? NullLong(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? Convert.ToInt64(n.GetValue<double>()) : null;
    private static double Dbl(JsonObject o, string k, double d) => o.TryGetPropertyValue(k, out var n) && n != null ? n.GetValue<double>() : d;
    private static double? NullDbl(JsonObject o, string k) => o.TryGetPropertyValue(k, out var n) && n != null ? n.GetValue<double>() : null;
    private static List<string>? StrList(JsonObject o, string k) =>
        o.TryGetPropertyValue(k, out var n) && n is JsonArray arr ? arr.Where(x => x != null).Select(x => x!.GetValue<string>()).ToList() : null;

    public void Dispose()
    {
        Reset();
        _evalLock.Dispose();
    }
}
