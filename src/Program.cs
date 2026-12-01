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
            await mcp.RunAsync();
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

            object result = cmd switch
            {
                "list-apps" => new
                {
                    status = "ok",
                    apps = svc.Windows.ListApps(
                        GetOpt(opts, "query"),
                        !opts.ContainsKey("running-only"))
                },
                "launch-app" => await Task.Run(() =>
                {
                    var (ok, method, wins) = svc.Windows.LaunchApp(
                        RequireOpt(opts, "app"),
                        GetOpt(opts, "args"),
                        GetIntOpt(opts, "wait-ms", 3000));
                    return (object)new { status = "ok", launched = ok, launchMethod = method, windows = wins };
                }),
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
                    maxElements: GetIntOpt(opts, "max-elements", 300),
                    maxWidth: GetIntOpt(opts, "max-width", 1440),
                    includePopups: true,
                    preferWgc: !opts.ContainsKey("no-wgc"),
                    format: GetOpt(opts, "format") ?? "png",
                    quality: GetIntOpt(opts, "quality", 85)),
                "inspect-region" => await svc.InspectRegionAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    region: GetOpt(opts, "region"),
                    x: GetNullableDoubleOpt(opts, "x"),
                    y: GetNullableDoubleOpt(opts, "y"),
                    width: GetNullableDoubleOpt(opts, "width"),
                    height: GetNullableDoubleOpt(opts, "height"),
                    zoom: GetNullableDoubleOpt(opts, "zoom") ?? 2.0,
                    includeOcr: !opts.ContainsKey("no-ocr"),
                    format: GetOpt(opts, "format") ?? "png",
                    quality: GetIntOpt(opts, "quality", 85)),
                "screenshot" => new
                {
                    status = "ok",
                    screenshot = svc.Capture.CaptureDesktop(
                        svc.State,
                        GetNullableIntOpt(opts, "monitor"),
                        opts.ContainsKey("grid"),
                        !opts.ContainsKey("no-cursor"),
                        GetIntOpt(opts, "max-width", 1600),
                        GetOpt(opts, "out"),
                        GetOpt(opts, "format") ?? "png",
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
                    clickCount: GetIntOpt(opts, "clicks", 1)),
                "type" => await svc.TypeTextAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    text: RequireOpt(opts, "text"),
                    method: GetOpt(opts, "method") ?? "auto",
                    clearFirst: opts.ContainsKey("clear"),
                    pressEnter: opts.ContainsKey("enter")),
                "key" or "press-key" => await svc.PressKeyAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    key: GetOpt(opts, "key") ?? RequireOpt(opts, "keys"),
                    repeat: GetIntOpt(opts, "repeat", 1),
                    holdMs: GetIntOpt(opts, "hold-ms", 0),
                    useScanCode: opts.ContainsKey("scancode")),
                "hold-key" => await svc.HoldKeyAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    key: RequireOpt(opts, "key"),
                    durationMs: GetIntOpt(opts, "duration-ms", 500),
                    useScanCode: !opts.ContainsKey("no-scancode")),
                "mouse-relative" => await svc.MouseRelativeAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    dx: GetIntOpt(opts, "dx", 0),
                    dy: GetIntOpt(opts, "dy", 0),
                    steps: GetIntOpt(opts, "steps", 12),
                    durationMs: GetIntOpt(opts, "duration-ms", 180)),
                "scroll" => await svc.ScrollAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    x: GetNullableDoubleOpt(opts, "x") ?? 0,
                    y: GetNullableDoubleOpt(opts, "y") ?? 0,
                    scrollX: GetIntOpt(opts, "scroll-x", 0),
                    scrollY: GetIntOpt(opts, "scroll-y", GetIntOpt(opts, "clicks", 0) * -120)),
                "drag" => await svc.DragAsync(
                    windowId: GetNullableLongOpt(opts, "window-id"),
                    fromX: GetDoubleOpt(opts, "from-x", "start-x"),
                    fromY: GetDoubleOpt(opts, "from-y", "start-y"),
                    toX: GetDoubleOpt(opts, "to-x", "end-x"),
                    toY: GetDoubleOpt(opts, "to-y", "end-y"),
                    button: GetOpt(opts, "button") ?? "left",
                    durationMs: GetIntOpt(opts, "duration-ms", 280)),
                "wait" => await svc.WaitForAsync(
                    GetIntOpt(opts, "ms", 500),
                    GetOpt(opts, "title"),
                    GetIntOpt(opts, "timeout-ms", 5000)),
                "ocr-file" => new
                {
                    status = "ok",
                    lines = await svc.Capture.RunWindowsOcrAsync(File.ReadAllBytes(RequireOpt(opts, "path")))
                },
                "self-test" => await RunSelfTestAsync(svc, opts),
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

    private static async Task<object> RunSelfTestAsync(ComputerUseService svc, Dictionary<string, string?> opts)
    {
        bool wgcReady = svc.Capture.TryWarmUpWgc(out string? wgcLastError);
        var (ocrAvailable, ocrLanguage) = svc.Capture.ProbeWindowsOcr();
        bool uiaAvailable = svc.Uia.ProbeAvailability();

        bool? nodeReplAvailable = null;
        string? nodeReplError = null;
        if (!opts.ContainsKey("skip-repl"))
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

        return new
        {
            status = "ok",
            version = "3.0.0",
            inputStructBytes = Marshal.SizeOf<INPUT>(),
            wgcSupported = svc.Capture.IsWgcSupported,
            wgcDeviceReady = wgcReady,
            wgcLastError,
            ocrAvailable,
            ocrLanguage,
            uiaAvailable,
            nodeReplAvailable,
            nodeReplError,
            desktopLocked = svc.Windows.IsDesktopLocked(),
            screenCurtain = svc.Windows.DetectScreenCurtain(),
            monitors = svc.Capture.ListMonitors(),
            openWindowCount = svc.Windows.ListWindows().Count,
            installedAppCount = svc.Windows.ListApps(includeInstalled: true).Count
        };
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
        var wins = svc.Windows.ListWindows(GetOpt(opts, "query"), GetNullableIntOpt(opts, "pid"));
        return new { status = "ok", count = wins.Count, windows = wins };
    }

    private static Dictionary<string, string?> ParseArgs(string[] raw)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i].StartsWith("--"))
            {
                string key = raw[i][2..];
                if (i + 1 < raw.Length && !raw[i + 1].StartsWith("--"))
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

    private static double? GetNullableDoubleOpt(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out var v) && double.TryParse(v, out double n) ? n : null;

    private static double GetDoubleOpt(Dictionary<string, string?> opts, string primary, string alias)
    {
        if (opts.TryGetValue(primary, out var v1) && double.TryParse(v1, out double n1)) return n1;
        if (opts.TryGetValue(alias, out var v2) && double.TryParse(v2, out double n2)) return n2;
        throw new ArgumentException($"Missing required option --{primary}");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
        ComputerUseServer v3.0 (Windows Window2: WGC + UIA3 + Game SendInput + OCR + Persistent JS REPL)
        Usage:
          ComputerUseServer --mcp
          ComputerUseServer list-apps | launch-app | list-windows | activate | window-state | inspect-region
          ComputerUseServer click | type | press-key | hold-key | mouse-relative | scroll | drag | screenshot | wait | ocr-file | self-test
        """);
    }
}
