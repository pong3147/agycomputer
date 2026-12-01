using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ComputerUseServer;

public sealed class McpServer : IDisposable
{
    private readonly ComputerUseService _svc;
    private readonly JsReplHost _repl;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _toolLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new();
    private readonly object _inflightLock = new();
    private readonly HashSet<Task> _inflightTasks = new();

    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18"
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions RawNodeOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public McpServer(ComputerUseService svc)
    {
        _svc = svc;
        _repl = new JsReplHost(svc);
    }

    private static JsonArray BuildToolList()
    {
        string schema = """
        [
          {
            "name": "computer_list_apps",
            "description": "List installed Windows apps (Start Menu & Store/UWP) and currently running apps, including each app's open targetable windows. Read-only and non-intrusive (does not touch focus, mouse, or clipboard).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Optional case-insensitive filter matching app displayName, id, or open window titles." },
                "include_installed": { "type": "boolean", "default": true, "description": "Include non-running installed Windows apps from AppsFolder (default: true). Set false for fastest running-only inventory." }
              }
            }
          },
          {
            "name": "computer_launch_app",
            "description": "Launch a Windows app by canonical app id from computer_list_apps (UWP AUMID or Start Menu id) or explicit .exe path, wait for its window to appear, and return the opened window(s).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "app": { "type": "string", "description": "Canonical app id from computer_list_apps, or explicit .exe path (e.g. 'notepad.exe')." },
                "arguments": { "type": "string", "description": "Optional command-line arguments when launching an .exe." },
                "wait_ms": { "type": "integer", "default": 3000, "description": "Max milliseconds to wait for the app window to appear (default: 3000)." }
              },
              "required": ["app"]
            }
          },
          {
            "name": "computer_list_windows",
            "description": "List currently open, visible, non-cloaked targetable Windows desktop windows with id (HWND), app, displayName, pid, title, bounds, minimized/foreground state, and ownerWindowId. Read-only and non-intrusive.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Optional substring filter on title, displayName, or app." },
                "pid": { "type": "integer", "description": "Optional process ID filter." },
                "include_minimized": { "type": "boolean", "default": true }
              }
            }
          },
          {
            "name": "computer_get_window",
            "description": "Rehydrate and verify a previously returned window by its numeric window_id (checks it still exists and returns fresh bounds/title).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Window id returned by computer_list_apps or computer_list_windows." }
              },
              "required": ["window_id"]
            }
          },
          {
            "name": "computer_activate_window",
            "description": "Restore (if minimized) and reliably bring an open window to the foreground. Input tools activate their target window automatically, so call this explicitly when restoring a minimized window or recovering from occlusion.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Window id to activate." }
              },
              "required": ["window_id"]
            }
          },
          {
            "name": "computer_get_window_state",
            "description": "Non-intrusively capture a point-in-time snapshot of a specific window (or foreground window if omitted) without stealing focus or moving the mouse. Uses 3-tier occluded-safe capture (Windows.Graphics.Capture WGC -> PrintWindow -> screen fallback) for DirectX/Vulkan games and native apps, returns inline MCP screenshot + screenshotId, and optionally extracts the UIA v3 indexed accessibility tree ([0..N], focusedElement, selectedElements, selectedText, documentText), Set-of-Marks badges, and native Korean/English Windows OCR.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (recommended). Omit to inspect the current foreground window." },
                "include_screenshot": { "type": "boolean", "default": true, "description": "Capture occluded-safe window screenshot (+ owned popups/menus) and return inline image + screenshotId (default: true)." },
                "include_text": { "type": "boolean", "default": true, "description": "Capture UIA3 accessibility tree with sequential [element_index] ids (default: true). Set false for games/canvas to save latency." },
                "include_ocr": { "type": "boolean", "default": false, "description": "Run built-in Korean/English Windows OCR on the lossless screenshot." },
                "annotate": { "type": "boolean", "default": false, "description": "Overlay subtle numbered [idx] Set-of-Marks badges on interactive UIA elements." },
                "prefer_wgc": { "type": "boolean", "default": true, "description": "Prefer Windows.Graphics.Capture (WGC) for DirectX/GPU/occluded windows before PrintWindow (default: true)." },
                "max_elements": { "type": "integer", "default": 300 },
                "max_width": { "type": "integer", "default": 1440 },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "png", "description": "Image encoding format ('png' or 'jpeg')." },
                "quality": { "type": "integer", "default": 85, "description": "JPEG quality (30-100, default: 85) when format is 'jpeg'." }
              }
            }
          },
          {
            "name": "computer_inspect_region",
            "description": "Crop a specific region of a window at FULL native physical resolution (via WGC/PrintWindow without stealing focus), upscale it (zoom), run built-in Korean/English Windows OCR on the lossless crop, and return the sharp zoomed image inline with a clickable screenshot_id. Ideal for game minimaps, HP/MP HUD bars, dialogue boxes, item tooltips, or small dense UI text.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (omit for foreground window)." },
                "region": { "type": "string", "description": "Named preset region: 'top_left', 'top_right', 'bottom_left', 'bottom_right', 'top', 'hud_top', 'bottom', 'dialog_bottom', 'left', 'right', 'center', 'minimap_tr', 'minimap_br', 'minimap_tl', 'minimap_bl', 'full'." },
                "x": { "type": "number", "description": "Custom region left (pixels or normalized 0.0-1.0 when all four x,y,width,height <= 1.0)." },
                "y": { "type": "number", "description": "Custom region top." },
                "width": { "type": "number", "description": "Custom region width." },
                "height": { "type": "number", "description": "Custom region height." },
                "zoom": { "type": "number", "default": 2.0, "description": "Upscale factor (0.5-4.0, default: 2.0) for crisp vision & OCR on small game/UI text." },
                "include_ocr": { "type": "boolean", "default": true, "description": "Run Korean/English Windows OCR on the zoomed crop (default: true)." },
                "prefer_wgc": { "type": "boolean", "default": true },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "png", "description": "Image encoding format ('png' or 'jpeg')." },
                "quality": { "type": "integer", "default": 85, "description": "JPEG quality (30-100, default: 85) when format is 'jpeg'." }
              }
            }
          },
          {
            "name": "computer_click",
            "description": "Click either an indexed UIA element from the latest computer_get_window_state (preferred for native apps) OR coordinates (mapped cleanly via screenshot_id from full window or zoomed region capture). Auto-activates target window and verifies occlusion.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer", "description": "Element index [N] from the latest computer_get_window_state accessibility tree." },
                "screenshot_id": { "type": "string", "description": "screenshotId from computer_get_window_state, computer_inspect_region, or computer_screenshot." },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                "click_count": { "type": "integer", "default": 1 },
                "modifiers": { "type": "array", "items": { "type": "string" } },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              }
            }
          },
          {
            "name": "computer_set_value",
            "description": "Replace the text/value of an indexed editable UIA element directly via UIA ValuePattern (instant, Korean/Unicode-safe, clipboard-free), automatically falling back to click + clear + Unicode typing when ValuePattern is unsupported.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer" },
                "value": { "type": "string" },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["window_id", "element_index", "value"]
            }
          },
          {
            "name": "computer_type",
            "description": "Type literal text into the focused element of a window using Win32 SendInput KEYEVENTF_UNICODE (Korean/CJK/Unicode safe regardless of IME, never clobbers clipboard up to 250 chars; saves & restores all HGLOBAL clipboard formats for large blocks).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "text": { "type": "string" },
                "method": { "type": "string", "enum": ["auto", "unicode", "clipboard"], "default": "auto" },
                "clear_first": { "type": "boolean", "default": false },
                "press_enter": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["text"]
            }
          },
          {
            "name": "computer_press_key",
            "description": "Press a key or '+'-separated key chord via Win32 SendInput. Supports standard names ('ctrl+s', 'ctrl++', 'enter', 'esc', 'up', 'w') AND X11 keysyms ('Control_L+Shift_L+period', 'Return', 'KP_0'). Set scancode=true (and optional hold_ms=65) for DirectInput/RawInput games so 60fps game loops never miss taps.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string" },
                "repeat": { "type": "integer", "default": 1 },
                "hold_ms": { "type": "integer", "default": 0, "description": "Duration in ms to hold key before release (0 = default: 15ms desktop / 65ms when scancode=true)." },
                "scancode": { "type": "boolean", "default": false, "description": "Send pure hardware scan code (KEYEVENTF_SCANCODE, wVk=0) for games (DirectInput/RawInput/Unity/Unreal)." },
                "interval_ms": { "type": "integer", "default": 45, "description": "Delay between repeats (ms)." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["key"]
            }
          },
          {
            "name": "computer_hold_key",
            "description": "Continuously hold a single key or chord (e.g. 'w', 'shift+w', 'left', 'space') for duration_ms using hardware scan codes by default. Built for walking/running/charging actions in games.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string", "description": "Key or chord to hold (e.g. 'w', 'shift+w', 'up')." },
                "duration_ms": { "type": "integer", "default": 500, "description": "Hold duration in ms (30-15000)." },
                "scancode": { "type": "boolean", "default": true, "description": "Use hardware scan codes (default: true for game compatibility)." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 150 }
              },
              "required": ["key", "duration_ms"]
            }
          },
          {
            "name": "computer_mouse_relative",
            "description": "Move the mouse by relative pixel deltas (dx, dy) without absolute cursor positioning, smoothly interpolated over steps. Built for turning 3D game cameras (positive dx = look right, negative dx = look left, positive dy = look down, negative dy = look up).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "dx": { "type": "integer", "description": "Horizontal relative movement (+ right, - left)." },
                "dy": { "type": "integer", "default": 0, "description": "Vertical relative movement (+ down, - up)." },
                "steps": { "type": "integer", "default": 12, "description": "Interpolation steps (1-120)." },
                "duration_ms": { "type": "integer", "default": 180, "description": "Total duration of smooth turn (ms)." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 150 }
              },
              "required": ["dx"]
            }
          },
          {
            "name": "computer_scroll",
            "description": "Scroll vertically and/or horizontally at a coordinate in a window. Positive scroll_y scrolls DOWN, negative scrolls UP; positive scroll_x scrolls RIGHT, negative scrolls LEFT (120 = 1 notch).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "screenshot_id": { "type": "string" },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "scroll_x": { "type": "integer", "default": 0 },
                "scroll_y": { "type": "integer", "default": 0 },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["x", "y"]
            }
          },
          {
            "name": "computer_drag",
            "description": "Smoothly drag the mouse from (from_x, from_y) to (to_x, to_y) in window-relative or screenshot coordinates.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "screenshot_id": { "type": "string" },
                "from_x": { "type": "number" },
                "from_y": { "type": "number" },
                "to_x": { "type": "number" },
                "to_y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right"], "default": "left" },
                "duration_ms": { "type": "integer", "default": 280 },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["from_x", "from_y", "to_x", "to_y"]
            }
          },
          {
            "name": "computer_secondary_action",
            "description": "Invoke a native Windows UI Automation control pattern on an indexed element: Invoke, Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, Scroll Up, Scroll Down, Scroll Left, Scroll Right, ScrollIntoView, Focus, Raise, ContextMenu, Increment, Decrement.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer" },
                "action": { "type": "string" },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["window_id", "element_index", "action"]
            }
          },
          {
            "name": "computer_sequence",
            "description": "Execute a rapid deterministic sequence of actions (press_key, hold_key, mouse_relative, click, type, wait) inside a single native call with millisecond timing, then optionally capture the resulting window state. Ideal for game movement/menu combos or multi-step UI shortcuts.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "scancode": { "type": "boolean", "default": true, "description": "Default scancode mode for key steps in this sequence (default: true)." },
                "steps": {
                  "type": "array",
                  "description": "Ordered action steps, e.g. [{type:'hold_key', key:'w', duration_ms:800}, {type:'press_key', key:'e'}, {type:'wait', ms:300}, {type:'mouse_relative', dx:240, dy:0}].",
                  "items": {
                    "type": "object",
                    "properties": {
                      "type": { "type": "string", "enum": ["press_key", "hold_key", "mouse_relative", "click", "type", "wait"] }
                    },
                    "required": ["type"]
                  }
                },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "screenshot" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["steps"]
            }
          },
          {
            "name": "computer_js",
            "description": "Execute JavaScript in a hardened persistent Node.js REPL session (ChatGPT node_repl / cua_repl pattern) with globalThis.sky bound directly to this native Windows UIA3/WGC/SendInput/Game/OCR engine, plus write(), emitImage(), and sleep(). State stored on globalThis persists across calls. Use for multi-step loops, conditional branching, app/window filtering, or batched act-and-verify workflows in one turn.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "code": { "type": "string", "description": "Async JavaScript cell (top-level await supported). Pre-bound globals: sky, write, emitImage, sleep, nodeRepl, console. Store persistent state on globalThis." },
                "timeout_ms": { "type": "integer", "default": 30000, "description": "Max execution time in ms (1000-120000)." }
              },
              "required": ["code"]
            }
          },
          {
            "name": "computer_js_reset",
            "description": "Reset the persistent computer_js Node.js REPL session, clearing all globalThis JS variables without closing desktop apps or windows.",
            "inputSchema": {
              "type": "object",
              "properties": {}
            }
          },
          {
            "name": "computer_screenshot",
            "description": "Capture the full desktop or a specific monitor (multi-monitor aware). Returns inline MCP image + saved path + screenshotId. Prefer computer_get_window_state or computer_inspect_region when targeting a specific window.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "monitor_index": { "type": "integer" },
                "grid": { "type": "boolean", "default": false },
                "cursor": { "type": "boolean", "default": true },
                "max_width": { "type": "integer", "default": 1600 },
                "output_path": { "type": "string" },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "png", "description": "Image encoding format ('png' or 'jpeg')." },
                "quality": { "type": "integer", "default": 85, "description": "JPEG quality (30-100, default: 85) when format is 'jpeg'." }
              }
            }
          },
          {
            "name": "computer_wait",
            "description": "Wait for a short duration (ms) OR poll until a window matching wait_for_window_title appears.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "ms": { "type": "integer", "default": 500 },
                "wait_for_window_title": { "type": "string" },
                "timeout_ms": { "type": "integer", "default": 5000 }
              }
            }
          }
        ]
        """;
        return JsonNode.Parse(schema)!.AsArray();
    }

    public async Task RunAsync()
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);

        var tools = BuildToolList();
        string? line;
        while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? req;
            try { req = JsonNode.Parse(line); }
            catch { continue; }
            if (req == null) continue;

            string? method = req["method"]?.GetValue<string>();
            JsonNode? id = req["id"]?.DeepClone();

            if (method == "initialize")
            {
                string? clientProto = req["params"]?["protocolVersion"]?.GetValue<string>();
                string negotiated = clientProto != null && SupportedProtocolVersions.Contains(clientProto)
                    ? clientProto
                    : "2024-11-05";

                await WriteResponseAsync(id, new JsonObject
                {
                    ["protocolVersion"] = negotiated,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject(),
                        ["resources"] = new JsonObject(),
                        ["prompts"] = new JsonObject()
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "computer-use-desktop",
                        ["version"] = "3.0.0"
                    }
                }).ConfigureAwait(false);
            }
            else if (method == "notifications/initialized")
            {
                continue;
            }
            else if (method == "notifications/cancelled")
            {
                var reqIdNode = req["params"]?["requestId"];
                string? reqKey = NormalizeRequestIdKey(reqIdNode);
                if (reqKey != null && _activeRequests.TryGetValue(reqKey, out var cts))
                {
                    try { cts.Cancel(); } catch { }
                }
            }
            else if (method == "ping")
            {
                await WriteResponseAsync(id, new JsonObject()).ConfigureAwait(false);
            }
            else if (method == "tools/list")
            {
                await WriteResponseAsync(id, new JsonObject { ["tools"] = tools.DeepClone() }).ConfigureAwait(false);
            }
            else if (method == "resources/list")
            {
                await WriteResponseAsync(id, new JsonObject { ["resources"] = new JsonArray() }).ConfigureAwait(false);
            }
            else if (method == "prompts/list")
            {
                await WriteResponseAsync(id, new JsonObject { ["prompts"] = new JsonArray() }).ConfigureAwait(false);
            }
            else if (method == "tools/call")
            {
                var p = req["params"]?.AsObject();
                string toolName = p?["name"]?.GetValue<string>() ?? "";
                var args = p?["arguments"]?.AsObject() ?? new JsonObject();
                string reqKey = NormalizeRequestIdKey(id) ?? Guid.NewGuid().ToString("N");
                var cts = new CancellationTokenSource();
                _activeRequests[reqKey] = cts;

                var task = Task.Run(async () =>
                {
                    bool lockHeld = false;
                    try
                    {
                        await _toolLock.WaitAsync(cts.Token).ConfigureAwait(false);
                        lockHeld = true;

                        var (content, isError) = await DispatchToolAsync(toolName, args, cts.Token).ConfigureAwait(false);
                        await WriteResponseAsync(id, new JsonObject
                        {
                            ["content"] = content,
                            ["isError"] = isError
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        var cancelText = JsonSerializer.Serialize(new { status = "cancelled", message = "Request cancelled." }, JsonOpts);
                        await WriteResponseAsync(id, new JsonObject
                        {
                            ["content"] = new JsonArray
                            {
                                new JsonObject { ["type"] = "text", ["text"] = cancelText }
                            },
                            ["isError"] = true
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        var errText = JsonSerializer.Serialize(new { status = "error", message = ex.Message }, JsonOpts);
                        await WriteResponseAsync(id, new JsonObject
                        {
                            ["content"] = new JsonArray
                            {
                                new JsonObject { ["type"] = "text", ["text"] = errText }
                            },
                            ["isError"] = true
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (lockHeld) _toolLock.Release();
                        _activeRequests.TryRemove(reqKey, out _);
                        cts.Dispose();
                    }
                });

                TrackInflight(task);
            }
            else if (id != null)
            {
                var errObj = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32601,
                        ["message"] = $"Method not found: {method}"
                    }
                };
                await WriteRawJsonAsync(errObj).ConfigureAwait(false);
            }
        }

        Task[] remaining;
        lock (_inflightLock)
        {
            remaining = _inflightTasks.ToArray();
        }
        if (remaining.Length > 0)
        {
            await Task.WhenAll(remaining).ConfigureAwait(false);
        }
    }

    private void TrackInflight(Task task)
    {
        lock (_inflightLock)
        {
            _inflightTasks.Add(task);
        }
        _ = task.ContinueWith(t =>
        {
            lock (_inflightLock)
            {
                _inflightTasks.Remove(t);
            }
        }, TaskScheduler.Default);
    }

    private static string? NormalizeRequestIdKey(JsonNode? idNode)
    {
        if (idNode == null) return null;
        return idNode.ToJsonString(RawNodeOpts);
    }

    private async Task WriteResponseAsync(JsonNode? id, JsonObject result)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result
        };
        await WriteRawJsonAsync(resp).ConfigureAwait(false);
    }

    private async Task WriteRawJsonAsync(JsonObject obj)
    {
        string json = obj.ToJsonString(RawNodeOpts);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await Console.Out.WriteLineAsync(json).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(JsonArray Content, bool IsError)> DispatchToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        var content = new JsonArray();
        bool isError = false;

        switch (name)
        {
            case "computer_list_apps":
            {
                string? query = GetString(args, "query");
                bool includeInstalled = GetBool(args, "include_installed", true);
                var apps = _svc.Windows.ListApps(query, includeInstalled);
                AddText(content, new { status = "ok", count = apps.Count, apps });
                break;
            }

            case "computer_launch_app":
            {
                string app = GetRequiredString(args, "app");
                string? arguments = GetString(args, "arguments");
                int waitMs = GetInt(args, "wait_ms", 3000);
                var (launched, method, wins) = _svc.Windows.LaunchApp(app, arguments, waitMs);
                AddText(content, new { status = "ok", launched, launchMethod = method, windows = wins });
                break;
            }

            case "computer_list_windows":
            {
                string? query = GetString(args, "query");
                int? pid = GetNullableInt(args, "pid");
                bool includeMinimized = GetBool(args, "include_minimized", true);
                var wins = _svc.Windows.ListWindows(query, pid, includeMinimized);
                var curtain = _svc.Windows.DetectScreenCurtain();
                AddText(content, new { status = "ok", count = wins.Count, windows = wins, screenCurtain = curtain });
                break;
            }

            case "computer_get_window":
            {
                long winId = GetRequiredLong(args, "window_id");
                var win = _svc.Windows.GetWindow(winId);
                AddText(content, new { status = "ok", window = win });
                break;
            }

            case "computer_activate_window":
            {
                long winId = GetRequiredLong(args, "window_id");
                var win = _svc.Windows.ActivateWindow(winId);
                AddText(content, new { status = "ok", window = win });
                break;
            }

            case "computer_get_window_state":
            {
                long? winId = GetNullableLong(args, "window_id");
                bool incShot = GetBool(args, "include_screenshot", true);
                bool incText = GetBool(args, "include_text", true);
                bool incOcr = GetBool(args, "include_ocr", false);
                bool annotate = GetBool(args, "annotate", false);
                bool preferWgc = GetBool(args, "prefer_wgc", true);
                int maxEl = GetInt(args, "max_elements", 300);
                int maxW = GetInt(args, "max_width", 1440);
                string format = GetString(args, "format") ?? "png";
                int quality = GetInt(args, "quality", 85);
                var state = await _svc.GetWindowStateAsync(
                    winId, incShot, incText, incOcr, annotate, maxEl, maxW,
                    includePopups: true, preferWgc: preferWgc, format: format, quality: quality, ct: ct).ConfigureAwait(false);
                AddText(content, state);
                AppendScreenshotImages(content, state.Screenshots);
                break;
            }

            case "computer_inspect_region":
            {
                long? winId = GetNullableLong(args, "window_id");
                string? region = GetString(args, "region");
                double? x = GetNullableDouble(args, "x");
                double? y = GetNullableDouble(args, "y");
                double? w = GetNullableDouble(args, "width");
                double? h = GetNullableDouble(args, "height");
                double zoom = GetNullableDouble(args, "zoom") ?? 2.0;
                bool incOcr = GetBool(args, "include_ocr", true);
                bool preferWgc = GetBool(args, "prefer_wgc", true);
                string format = GetString(args, "format") ?? "png";
                int quality = GetInt(args, "quality", 85);

                var res = await _svc.InspectRegionAsync(
                    winId, region, x, y, w, h, zoom, incOcr, preferWgc, format, quality, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.Screenshot?.ImageBytes != null)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = Convert.ToBase64String(res.Screenshot.ImageBytes),
                        ["mimeType"] = res.Screenshot.MimeType
                    });
                }
                break;
            }

            case "computer_click":
            {
                long? winId = GetNullableLong(args, "window_id");
                int? elIdx = GetNullableInt(args, "element_index");
                double? x = GetNullableDouble(args, "x");
                double? y = GetNullableDouble(args, "y");
                string? ssId = GetString(args, "screenshot_id");
                string button = GetString(args, "button") ?? "left";
                int clicks = GetInt(args, "click_count", GetInt(args, "clicks", 1));
                var mods = GetStringList(args, "modifiers");
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.ClickAsync(winId, elIdx, x, y, ssId, button, clicks, mods, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_set_value":
            {
                long winId = GetRequiredLong(args, "window_id");
                int elIdx = GetRequiredInt(args, "element_index");
                string val = GetRequiredString(args, "value");
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.SetValueAsync(winId, elIdx, val, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_type":
            {
                long? winId = GetNullableLong(args, "window_id");
                string text = GetRequiredString(args, "text");
                string method = GetString(args, "method") ?? "auto";
                bool clearFirst = GetBool(args, "clear_first", false);
                bool pressEnter = GetBool(args, "press_enter", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.TypeTextAsync(winId, text, method, clearFirst, pressEnter, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_press_key":
            {
                long? winId = GetNullableLong(args, "window_id");
                string key = GetString(args, "key") ?? GetRequiredString(args, "keys");
                int repeat = GetInt(args, "repeat", 1);
                int holdMs = GetInt(args, "hold_ms", 0);
                bool scancode = GetBool(args, "scancode", false);
                int intervalMs = GetInt(args, "interval_ms", 45);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.PressKeyAsync(winId, key, repeat, holdMs, scancode, intervalMs, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_hold_key":
            {
                long? winId = GetNullableLong(args, "window_id");
                string key = GetRequiredString(args, "key");
                int durationMs = GetInt(args, "duration_ms", 500);
                bool scancode = GetBool(args, "scancode", true);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 150);

                var res = await _svc.HoldKeyAsync(winId, key, durationMs, scancode, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_mouse_relative":
            {
                long? winId = GetNullableLong(args, "window_id");
                int dx = GetRequiredInt(args, "dx");
                int dy = GetInt(args, "dy", 0);
                int steps = GetInt(args, "steps", 12);
                int durationMs = GetInt(args, "duration_ms", 180);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 150);

                var res = await _svc.MouseRelativeAsync(winId, dx, dy, steps, durationMs, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_scroll":
            {
                long? winId = GetNullableLong(args, "window_id");
                string? ssId = GetString(args, "screenshot_id");
                double x = GetRequiredDouble(args, "x");
                double y = GetRequiredDouble(args, "y");
                int sx = GetInt(args, "scroll_x", 0);
                int sy = GetInt(args, "scroll_y", 0);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.ScrollAsync(winId, x, y, sx, sy, ssId, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_drag":
            {
                long? winId = GetNullableLong(args, "window_id");
                string? ssId = GetString(args, "screenshot_id");
                double fx = GetRequiredDouble(args, "from_x");
                double fy = GetRequiredDouble(args, "from_y");
                double tx = GetRequiredDouble(args, "to_x");
                double ty = GetRequiredDouble(args, "to_y");
                string button = GetString(args, "button") ?? "left";
                int durMs = GetInt(args, "duration_ms", 280);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.DragAsync(winId, fx, fy, tx, ty, ssId, button, durMs, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_secondary_action":
            {
                long winId = GetRequiredLong(args, "window_id");
                int elIdx = GetRequiredInt(args, "element_index");
                string action = GetRequiredString(args, "action");
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.PerformSecondaryActionAsync(winId, elIdx, action, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_sequence":
            {
                long? winId = GetNullableLong(args, "window_id");
                bool scancode = GetBool(args, "scancode", true);
                var steps = args["steps"]?.AsArray() ?? throw new ArgumentException("Missing required 'steps' array.");
                string refresh = GetString(args, "refresh") ?? "screenshot";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.ExecuteSequenceAsync(winId, steps, scancode, refresh, settleMs, ct).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_js":
            {
                string code = GetRequiredString(args, "code");
                int timeoutMs = GetInt(args, "timeout_ms", 30000);
                var evalRes = await _repl.EvalAsync(code, timeoutMs, ct).ConfigureAwait(false);
                if (!evalRes.Ok)
                {
                    isError = true;
                    AddText(content, new
                    {
                        status = "error",
                        output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                        message = evalRes.Error ?? "JS execution failed",
                        emittedImages = evalRes.ImagePaths.Count
                    });
                }
                else
                {
                    AddText(content, new
                    {
                        status = "ok",
                        output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                        value = evalRes.Value,
                        emittedImages = evalRes.ImagePaths.Count
                    });
                }

                foreach (var imgPath in evalRes.ImagePaths)
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(imgPath);
                        string mime = imgPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                      imgPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                            ? "image/jpeg" : "image/png";
                        content.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = Convert.ToBase64String(bytes),
                            ["mimeType"] = mime
                        });
                    }
                    catch { }
                }
                break;
            }

            case "computer_js_reset":
            {
                _repl.Reset();
                AddText(content, new { status = "ok", message = "JS REPL session reset cleanly." });
                break;
            }

            case "computer_screenshot":
            {
                int? monIdx = GetNullableInt(args, "monitor_index");
                bool grid = GetBool(args, "grid", false);
                bool cursor = GetBool(args, "cursor", true);
                int maxW = GetInt(args, "max_width", 1600);
                string? outPath = GetString(args, "output_path");
                string format = GetString(args, "format") ?? "png";
                int quality = GetInt(args, "quality", 85);

                var shot = _svc.Capture.CaptureDesktop(_svc.State, monIdx, grid, cursor, maxW, outPath, format, quality);
                var monitors = _svc.Capture.ListMonitors();
                var curtain = _svc.Windows.DetectScreenCurtain();
                string? warning = curtain != null
                    ? $"Sense Reader Screen Curtain ({curtain.Process}) is active, so full-desktop capture sees the black privacy curtain. Use computer_get_window_state to inspect individual windows privately without disabling Screen Curtain."
                    : null;
                AddText(content, new { status = "ok", screenshot = shot, monitors, screenCurtain = curtain, warning });
                if (shot.ImageBytes != null)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = Convert.ToBase64String(shot.ImageBytes),
                        ["mimeType"] = shot.MimeType
                    });
                }
                break;
            }

            case "computer_wait":
            {
                int ms = GetInt(args, "ms", 500);
                string? title = GetString(args, "wait_for_window_title");
                int timeoutMs = GetInt(args, "timeout_ms", 5000);
                var res = await _svc.WaitForAsync(ms, title, timeoutMs, ct).ConfigureAwait(false);
                AddText(content, res);
                break;
            }

            default:
                throw new ArgumentException($"Unknown tool: {name}");
        }

        return (content, isError);
    }

    private static void AddText(JsonArray content, object payload)
    {
        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = JsonSerializer.Serialize(payload, JsonOpts)
        });
    }

    private static void AppendScreenshotImages(JsonArray content, List<ScreenshotInfo> shots)
    {
        foreach (var shot in shots)
        {
            if (shot.ImageBytes == null || shot.ImageBytes.Length == 0) continue;
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(shot.ImageBytes),
                ["mimeType"] = shot.MimeType
            });
        }
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? node.GetValue<string>() : null;

    private static string GetRequiredString(JsonObject obj, string key) =>
        GetString(obj, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

    private static bool GetBool(JsonObject obj, string key, bool fallback) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? node.GetValue<bool>() : fallback;

    private static int GetInt(JsonObject obj, string key, int fallback) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? Convert.ToInt32(node.GetValue<double>()) : fallback;

    private static int GetRequiredInt(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null
            ? Convert.ToInt32(node.GetValue<double>())
            : throw new ArgumentException($"Missing required parameter '{key}'.");

    private static int? GetNullableInt(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? Convert.ToInt32(node.GetValue<double>()) : null;

    private static long GetRequiredLong(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null
            ? Convert.ToInt64(node.GetValue<double>())
            : throw new ArgumentException($"Missing required parameter '{key}'.");

    private static long? GetNullableLong(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? Convert.ToInt64(node.GetValue<double>()) : null;

    private static double GetRequiredDouble(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null
            ? node.GetValue<double>()
            : throw new ArgumentException($"Missing required parameter '{key}'.");

    private static double? GetNullableDouble(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node != null ? node.GetValue<double>() : null;

    private static List<string>? GetStringList(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonArray arr) return null;
        return arr.Where(x => x != null).Select(x => x!.GetValue<string>()).ToList();
    }

    public void Dispose()
    {
        foreach (var kv in _activeRequests)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        _repl.Dispose();
        _toolLock.Dispose();
        _writeLock.Dispose();
    }
}
