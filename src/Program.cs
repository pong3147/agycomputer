using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // Main MUST stay MTA (no [STAThread]) so UI Automation COM and WinRT WGC calls never deadlock.
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                SetProcessDPIAware();
        }
        catch { }

        Console.OutputEncoding = new UTF8Encoding(false);

        using var svc = new ComputerUseService();

        if (args.Contains("--mcp"))
        {
            using var mcp = new McpServer(svc);
            await mcp.RunAsync().ConfigureAwait(false);
            return 0;
        }

        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            string cmd = args[0].ToLowerInvariant();
            var opts = ParseArgs(args.Skip(1).ToArray());

            if (cmd == "self-test")
            {
                var (payload, exitCode) = await RunSelfTestAsync(svc, opts).ConfigureAwait(false);
                Console.WriteLine(JsonSerializer.Serialize(payload, PrettyJson));
                return exitCode;
            }

            if (cmd == "launch-app")
            {
                var (ok, method, wins) = await svc.Windows.LaunchAppAsync(
                    RequireOpt(opts, "app"),
                    GetOpt(opts, "args"),
                    GetIntOpt(opts, "wait-ms", 3000)).ConfigureAwait(false);
                var launchRes = new { status = ok ? "ok" : "error", launched = ok, launchMethod = method, windows = wins };
                Console.WriteLine(JsonSerializer.Serialize(launchRes, PrettyJson));
                return ok ? 0 : 1;
            }

            object result = cmd switch
            {
                "list-apps" => new
                {
                    status = "ok",
                    apps = svc.Windows.ListApps(
                        GetOpt(opts, "query"),
                        !opts.ContainsKey("running-only"))
                },
                "list-windows" or "windows" => HandleWindowsCli(svc, opts),
                "activate" => new
                {
                    status = "ok",
                    window = svc.Windows.ActivateWindow(GetLongOpt(opts, "window-id"))
                },
                "window-state" or "state" => await svc.GetWindowStateAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    includeScreenshot: !opts.ContainsKey("no-screenshot"),
                    includeText: !opts.ContainsKey("no-text"),
                    includeOcr: opts.ContainsKey("ocr"),
                    annotate: opts.ContainsKey("annotate"),
                    maxElements: GetIntOpt(opts, "max-elements", UiaEngine.DefaultMaxElements),
                    maxWidth: GetIntOpt(opts, "max-width", ScreenCapture.DefaultWindowMaxWidth),
                    includePopups: !opts.ContainsKey("no-popups"),
                    preferWgc: !opts.ContainsKey("no-wgc"),
                    format: GetOpt(opts, "format"),
                    quality: GetIntOpt(opts, "quality", 85),
                    ocrLanguage: GetOpt(opts, "ocr-lang"),
                    includeBounds: opts.ContainsKey("bounds")).ConfigureAwait(false),
                "inspect-region" => await svc.InspectRegionAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    region: GetOpt(opts, "region"),
                    x: GetNullableDoubleOpt(opts, "x"),
                    y: GetNullableDoubleOpt(opts, "y"),
                    width: GetNullableDoubleOpt(opts, "width"),
                    height: GetNullableDoubleOpt(opts, "height"),
                    zoom: GetNullableDoubleOpt(opts, "zoom") ?? 2.0,
                    includeOcr: !opts.ContainsKey("no-ocr"),
                    preferWgc: !opts.ContainsKey("no-wgc"),
                    format: GetOpt(opts, "format"),
                    quality: GetIntOpt(opts, "quality", 85),
                    ocrLanguage: GetOpt(opts, "ocr-lang")).ConfigureAwait(false),
                "screenshot" => new
                {
                    status = "ok",
                    screenshot = svc.Capture.CaptureDesktop(
                        svc.State,
                        GetNullableIntOpt(opts, "monitor"),
                        opts.ContainsKey("grid"),
                        !opts.ContainsKey("no-cursor"),
                        GetIntOpt(opts, "max-width", ScreenCapture.DefaultDesktopMaxWidth),
                        GetOpt(opts, "out"),
                        GetOpt(opts, "format"),
                        GetIntOpt(opts, "quality", 85)),
                    monitors = svc.Capture.ListMonitors()
                },
                "click" => await svc.ClickAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    elementIndex: GetNullableIntOpt(opts, "element-index"),
                    x: GetNullableDoubleOpt(opts, "x"),
                    y: GetNullableDoubleOpt(opts, "y"),
                    screenshotId: GetOpt(opts, "screenshot-id"),
                    button: GetOpt(opts, "button") ?? "left",
                    clickCount: GetIntOpt(opts, "clicks", 1),
                    restoreFocus: opts.ContainsKey("restore-focus")).ConfigureAwait(false),
                "type" => await svc.TypeTextAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    text: RequireOpt(opts, "text"),
                    method: GetOpt(opts, "method") ?? "auto",
                    clearFirst: opts.ContainsKey("clear"),
                    pressEnter: opts.ContainsKey("enter"),
                    sensitive: opts.ContainsKey("sensitive"),
                    restoreFocus: opts.ContainsKey("restore-focus")).ConfigureAwait(false),
                "key" or "press-key" => await svc.PressKeyAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    key: GetOpt(opts, "key") ?? RequireOpt(opts, "keys"),
                    repeat: GetIntOpt(opts, "repeat", 1),
                    holdMs: GetIntOpt(opts, "hold-ms", 0),
                    useScanCode: opts.ContainsKey("scancode"),
                    allowScreenReaderKeys: opts.ContainsKey("allow-screen-reader-keys"),
                    restoreFocus: opts.ContainsKey("restore-focus")).ConfigureAwait(false),
                "hold-key" => await svc.HoldKeyAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    key: RequireOpt(opts, "key"),
                    durationMs: GetIntOpt(opts, "duration-ms", 500),
                    useScanCode: !opts.ContainsKey("no-scancode"),
                    allowScreenReaderKeys: opts.ContainsKey("allow-screen-reader-keys"),
                    restoreFocus: opts.ContainsKey("restore-focus")).ConfigureAwait(false),
                "mouse-relative" => await svc.MouseRelativeAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    dx: GetIntOpt(opts, "dx", 0),
                    dy: GetIntOpt(opts, "dy", 0),
                    steps: GetIntOpt(opts, "steps", 12),
                    durationMs: GetIntOpt(opts, "duration-ms", 180)).ConfigureAwait(false),
                "scroll" => await svc.ScrollAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    x: GetNullableDoubleOpt(opts, "x") ?? 0,
                    y: GetNullableDoubleOpt(opts, "y") ?? 0,
                    scrollX: GetIntOpt(opts, "scroll-x", 0),
                    scrollY: GetIntOpt(opts, "scroll-y", GetIntOpt(opts, "clicks", 0) * -120)).ConfigureAwait(false),
                "drag" => await svc.DragAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    fromX: GetDoubleOpt(opts, "from-x", "start-x"),
                    fromY: GetDoubleOpt(opts, "from-y", "start-y"),
                    toX: GetDoubleOpt(opts, "to-x", "end-x"),
                    toY: GetDoubleOpt(opts, "to-y", "end-y"),
                    button: GetOpt(opts, "button") ?? "left",
                    durationMs: GetIntOpt(opts, "duration-ms", 280)).ConfigureAwait(false),
                "release-all-inputs" => HandleReleaseAllInputsCli(svc, opts),
                "wait" => await svc.WaitForAsync(
                    GetIntOpt(opts, "ms", 500),
                    GetOpt(opts, "title"),
                    GetIntOpt(opts, "timeout-ms", 5000)).ConfigureAwait(false),
                "ocr-file" => await HandleOcrFileCliAsync(svc, opts).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown command: {cmd}")
            };

            Console.WriteLine(JsonSerializer.Serialize(result, PrettyJson));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "error", message = ex.Message }, PrettyJson));
            return 1;
        }
    }

    private static object HandleReleaseAllInputsCli(ComputerUseService svc, Dictionary<string, string?> opts)
    {
        bool commonMods = opts.ContainsKey("common-modifiers");
        var (keys, mouse) = svc.Input.ReleaseAllHeldInputs(commonMods);
        return new
        {
            status = "ok",
            keysReleased = keys,
            mouseButtonsReleased = mouse,
            releasedCommonModifiers = commonMods
        };
    }

    private static async Task<object> HandleOcrFileCliAsync(ComputerUseService svc, Dictionary<string, string?> opts)
    {
        var ocrRes = await svc.Capture.RunWindowsOcrDetailedAsync(
            File.ReadAllBytes(RequireOpt(opts, "path")),
            GetOpt(opts, "ocr-lang")).ConfigureAwait(false);
        return new
        {
            status = ocrRes.Succeeded ? "ok" : "error",
            language = ocrRes.Language,
            availableLanguages = ocrRes.AvailableLanguages,
            warning = ocrRes.Warning,
            lines = ocrRes.Lines
        };
    }

    private static async Task<(string? Version, string? PermissionFlag, string? Error)> ProbeNodeRuntimeAsync()
    {
        try
        {
            string nodePath = JsReplHost.ResolveNodeExecutablePath();
            var psi = new ProcessStartInfo
            {
                FileName = nodePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-v");

            using var proc = Process.Start(psi);
            if (proc == null)
                return (null, null, $"Failed to start '{nodePath} -v'.");

            using var cts = new CancellationTokenSource(5000);
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = (await outTask.ConfigureAwait(false)).Trim();
            string stderr = (await errTask.ConfigureAwait(false)).Trim();

            if (proc.ExitCode != 0 || !JsReplHost.TryParseNodeVersion(stdout, out int major, out int minor))
                return (stdout, null, string.IsNullOrEmpty(stderr) ? $"Unexpected node -v output: '{stdout}'" : stderr);

            string permFlag = JsReplHost.GetPermissionFlagForNodeVersion(major, minor);
            return (stdout, permFlag, null);
        }
        catch (Exception ex)
        {
            return (null, null, ex.Message);
        }
    }

    private static async Task<(object Payload, int ExitCode)> RunSelfTestAsync(ComputerUseService svc, Dictionary<string, string?> opts)
    {
        bool strict = opts.ContainsKey("strict");
        var errors = new List<string>();
        var warnings = new List<string>();

        bool wgcSupported = svc.Capture.IsWgcSupported;
        bool wgcReady = svc.Capture.TryWarmUpWgc(out string? wgcLastError);
        var monitors = svc.Capture.ListMonitors();
        bool desktopLocked = svc.Windows.IsDesktopLocked();

        bool captureAvailable = wgcReady || monitors.Count > 0;
        if (!wgcReady && !string.IsNullOrWhiteSpace(wgcLastError))
            warnings.Add($"WGC warmup warning: {wgcLastError}");
        if (!captureAvailable)
            errors.Add("Neither WGC nor monitor/desktop capture is available.");
        else if (strict && !wgcReady)
            errors.Add($"WGC device is not ready in --strict mode: {wgcLastError ?? "unknown error"}.");

        var (ocrAvailable, ocrLanguage, availableOcrLanguages, koreanOcrAvailable, ocrWarning) =
            svc.Capture.ProbeWindowsOcrDetailed("ko");

        if (!ocrAvailable)
        {
            string msg = ocrWarning ?? "Windows OCR is unavailable (no OCR language packs installed).";
            if (strict) errors.Add(msg);
            else warnings.Add(msg);
        }
        else if (!koreanOcrAvailable)
        {
            string msg = ocrWarning ?? "Korean Windows OCR language pack ('ko-KR') is not installed.";
            if (strict) errors.Add(msg);
            else warnings.Add(msg);
        }

        bool uiaAvailable = svc.Uia.ProbeAvailability();
        if (!uiaAvailable)
            errors.Add("Windows UI Automation (UIA3) probe failed.");

        bool? nodeReplAvailable = null;
        string? nodeReplError = null;
        string? nodeVersion = null;
        string? nodePermissionModel = null;

        if (!opts.ContainsKey("skip-repl"))
        {
            var (ver, permFlag, verErr) = await ProbeNodeRuntimeAsync().ConfigureAwait(false);
            nodeVersion = ver;
            nodePermissionModel = permFlag;

            if (verErr != null)
            {
                nodeReplAvailable = false;
                nodeReplError = verErr;
            }
            else
            {
                try
                {
                    using var repl = new JsReplHost(svc);
                    var r = await repl.EvalAsync("return 1 + 1;", 8000).ConfigureAwait(false);
                    nodeReplAvailable = r.Ok && r.Value == "2";
                    if (nodeReplAvailable == false)
                        nodeReplError = r.Error ?? $"Unexpected REPL value: '{r.Value}'";
                }
                catch (Exception ex)
                {
                    nodeReplAvailable = false;
                    nodeReplError = ex.Message;
                }
            }

            if (nodeReplAvailable == false)
            {
                string msg = $"Node.js REPL probe failed: {nodeReplError}";
                if (strict) errors.Add(msg);
                else warnings.Add(msg);
            }
        }

        int exitCode = errors.Count > 0 ? 1 : 0;
        var payload = new
        {
            status = exitCode == 0 ? "ok" : "error",
            version = "3.0.0",
            inputStructBytes = Marshal.SizeOf<INPUT>(),
            wgcSupported,
            wgcDeviceReady = wgcReady,
            wgcLastError,
            ocrAvailable,
            ocrLanguage,
            koreanOcrAvailable,
            availableOcrLanguages,
            uiaAvailable,
            nodeReplAvailable,
            nodeReplError,
            nodeVersion,
            nodePermissionModel,
            desktopLocked,
            screenCurtain = svc.Windows.DetectScreenCurtain(),
            monitors,
            openWindowCount = svc.Windows.ListWindows().Count,
            installedAppCount = svc.Windows.ListApps(includeInstalled: true).Count,
            warnings = warnings.Count > 0 ? warnings : null,
            errors = errors.Count > 0 ? errors : null
        };

        return (payload, exitCode);
    }

    private static object HandleWindowsCli(ComputerUseService svc, Dictionary<string, string?> opts)
    {
        var focus = GetOpt(opts, "focus");
        if (!string.IsNullOrWhiteSpace(focus))
        {
            var found = svc.Windows.ListWindows(focus);
            if (found.Count == 0)
                throw new InvalidOperationException($"No visible window matching '{focus}'.");
            return new { status = "ok", focused = svc.Windows.ActivateWindow(found[0].Id) };
        }
        var wins = svc.Windows.ListWindows(
            GetOpt(opts, "query"),
            GetNullableIntOpt(opts, "pid"),
            includeMinimized: !opts.ContainsKey("no-minimized"),
            includeSystemOverlays: opts.ContainsKey("include-system-overlays"));
        return new { status = "ok", count = wins.Count, windows = wins, screenCurtain = svc.Windows.DetectScreenCurtain() };
    }

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "text", "title", "query", "value", "key", "keys", "url", "output", "out", "output-path", "path",
        "code", "region", "format", "action", "refresh", "method", "arguments", "args",
        "ocr-lang", "screenshot-id", "after-screenshot-id", "after-id", "state",
        "button", "app", "id", "window-id", "pid", "ms", "timeout-ms",
        "x", "y", "from-x", "from-y", "to-x", "to-y", "dx", "dy", "scroll-x", "scroll-y",
        "max-width", "max-elements", "quality", "zoom", "repeat", "hold-ms", "duration-ms",
        "settle-ms", "steps", "clicks", "click-count", "element-index", "monitor", "monitor-index",
        "modifiers", "wait-for-window-title", "wait-ms"
    };

    internal static Dictionary<string, string?> ParseArgs(string[] raw)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i].StartsWith("--", StringComparison.Ordinal))
            {
                string body = raw[i][2..];
                int eq = body.IndexOf('=');
                if (eq > 0)
                {
                    map[body[..eq]] = body[(eq + 1)..];
                    continue;
                }

                string key = body;
                if (i + 1 < raw.Length && (ValueOptions.Contains(key) || !raw[i + 1].StartsWith("--", StringComparison.Ordinal)))
                    map[key] = raw[++i];
                else
                    map[key] = "true";
            }
        }
        return map;
    }

    private static string? GetOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) ? v : null;

    private static string RequireOpt(Dictionary<string, string?> opts, string key) =>
        GetOpt(opts, key) ?? throw new ArgumentException($"Missing required option --{key}");

    private static int GetIntOpt(Dictionary<string, string?> opts, string key, int fallback) =>
        opts.TryGetValue(key, out var v) && int.TryParse(v, out int n) ? n : fallback;

    private static int? GetNullableIntOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) && int.TryParse(v, out int n) ? n : null;

    private static long GetLongOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) && long.TryParse(v, out long n)
            ? n : throw new ArgumentException($"Missing/invalid --{key}");

    private static long? GetNullableLongOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) && long.TryParse(v, out long n) ? n : null;

    internal static double? GetNullableDoubleOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n : null;

    internal static double GetDoubleOpt(Dictionary<string, string?> opts, string primary, string alias)
    {
        if (opts.TryGetValue(primary, out var v1) && double.TryParse(v1, NumberStyles.Float, CultureInfo.InvariantCulture, out double n1)) return n1;
        if (opts.TryGetValue(alias, out var v2) && double.TryParse(v2, NumberStyles.Float, CultureInfo.InvariantCulture, out double n2)) return n2;
        throw new ArgumentException($"Missing required option --{primary}");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
        ComputerUseServer v3.0 (Windows Window2: WGC + UIA3 + Game SendInput + OCR + Persistent JS REPL)
        Usage:
          ComputerUseServer --mcp
          ComputerUseServer list-apps | launch-app | list-windows | activate | window-state | inspect-region
          ComputerUseServer click | type | press-key | hold-key | mouse-relative | scroll | drag | release-all-inputs | screenshot | wait | ocr-file | self-test [--strict] [--skip-repl]
        """);
    }
}
