using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ComputerUseServer;

public sealed class McpServer : IDisposable
{
    internal const long MaxInlineImageBytes = 10L * 1024 * 1024;
    internal const int MaxInlineImagesPerResponse = 6;
    private const int ShutdownDrainTimeoutMs = 3000;

    private readonly ComputerUseService _svc;
    private readonly JsReplHost _repl;
    private readonly EmergencyStopMonitor _emergencyStop;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _toolLock = new(1, 1);
    private readonly object _activeReqLock = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _activeRequests = new(StringComparer.Ordinal);
    private readonly object _inflightLock = new();
    private readonly HashSet<Task> _inflightTasks = new();
    private volatile bool _stdoutBroken;
    private volatile string? _emergencyStopReason;
    private int _disposed;

    private const string LatestSupportedProtocolVersion = "2025-06-18";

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

    private static readonly HashSet<string> KnownToolNames = new(StringComparer.Ordinal)
    {
        "computer_list_apps",
        "computer_launch_app",
        "computer_list_windows",
        "computer_get_window",
        "computer_activate_window",
        "computer_get_window_state",
        "computer_inspect_region",
        "computer_click",
        "computer_set_value",
        "computer_type",
        "computer_press_key",
        "computer_hold_key",
        "computer_mouse_relative",
        "computer_scroll",
        "computer_drag",
        "computer_secondary_action",
        "computer_sequence",
        "computer_release_inputs",
        "computer_js",
        "computer_js_reset",
        "computer_screenshot",
        "computer_wait"
    };

    private static readonly HashSet<string> LockFreeReadOnlyTools = new(StringComparer.Ordinal)
    {
        "computer_list_apps",
        "computer_list_windows",
        "computer_get_window"
    };

    private static readonly HashSet<string> EmergencyStopTools = new(StringComparer.Ordinal)
    {
        "computer_launch_app",
        "computer_activate_window",
        "computer_click",
        "computer_set_value",
        "computer_type",
        "computer_press_key",
        "computer_hold_key",
        "computer_mouse_relative",
        "computer_scroll",
        "computer_drag",
        "computer_secondary_action",
        "computer_sequence",
        "computer_js"
    };

    private sealed class UnknownToolException : Exception
    {
        public UnknownToolException(string toolName) : base($"Unknown tool: {toolName}") { }
    }

    public McpServer(ComputerUseService svc)
    {
        _svc = svc;
        _repl = new JsReplHost(svc);
        _emergencyStop = new EmergencyStopMonitor(OnPhysicalEmergencyStop);
    }

    private void OnPhysicalEmergencyStop(string keyName)
    {
        _emergencyStopReason = $"Request cancelled by user physical emergency stop key ({keyName}).";
        CancelAllActiveRequests();
        try { _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers: true); } catch { }
    }

    internal static JsonArray BuildToolList()
    {
        string schema = """
        [
          {
            "name": "computer_list_apps",
            "description": "List installed and running Windows apps with open targetable windows.",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Case-insensitive filter on displayName, id, or window titles." },
                "include_installed": { "type": "boolean", "default": true, "description": "Include non-running installed apps (false for fastest running-only list)." }
              }
            }
          },
          {
            "name": "computer_launch_app",
            "description": "Launch a verified Windows app by app id from computer_list_apps or local non-interpreter .exe path and wait for its window.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "app": { "type": "string", "description": "App id from computer_list_apps or local .exe path." },
                "arguments": { "type": "string", "description": "Optional CLI arguments for local .exe." },
                "wait_ms": { "type": "integer", "default": 3000, "description": "Max ms to wait for window." }
              },
              "required": ["app"]
            }
          },
          {
            "name": "computer_list_windows",
            "description": "List visible targetable Windows desktop windows with HWND id, bounds, state, isElevated, and screenCurtain status.",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Substring filter on title, displayName, or app." },
                "pid": { "type": "integer", "description": "Optional process ID filter." },
                "include_minimized": { "type": "boolean", "default": true },
                "include_system_overlays": { "type": "boolean", "default": false, "description": "Include Toast notifications, Quick Settings, tray popups, and untitled alerts." }
              }
            }
          },
          {
            "name": "computer_get_window",
            "description": "Verify a window by numeric window_id and return fresh bounds, title, foreground, and isElevated state.",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Window id from computer_list_apps or computer_list_windows." }
              },
              "required": ["window_id"]
            }
          },
          {
            "name": "computer_activate_window",
            "description": "Restore if minimized and bring a visible responsive window to the foreground.",
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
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
            "description": "Capture a window snapshot without stealing focus: screenshots[].id, UIA3 [element_index] tree (passwords redacted), optional Windows OCR, imeState, and screenCurtain.",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (omit for foreground)." },
                "include_screenshot": { "type": "boolean", "default": true, "description": "Return inline window screenshot(s) (false for fast UIA-only)." },
                "include_text": { "type": "boolean", "default": true, "description": "Return UIA3 tree with [element_index] (false for games/canvas)." },
                "include_bounds": { "type": "boolean", "default": false, "description": "Include (x,y,wxh) bounds on UIA lines." },
                "include_ocr": { "type": "boolean", "default": false, "description": "Run built-in Windows OCR on lossless pixels." },
                "ocr_lang": { "type": "string", "description": "BCP-47 OCR tag (e.g. 'ko-KR', 'en-US')." },
                "annotate": { "type": "boolean", "default": false, "description": "Overlay [idx] badges on screenshot." },
                "include_popups": { "type": "boolean", "default": true, "description": "Capture owned popups." },
                "region": { "type": "object", "properties": { "x": { "type": "integer" }, "y": { "type": "integer" }, "width": { "type": "integer" }, "height": { "type": "integer" } }, "description": "Optional crop rect." },
                "prefer_wgc": { "type": "boolean", "default": true },
                "max_elements": { "type": "integer", "default": 150 },
                "max_width": { "type": "integer", "default": 1280 },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "jpeg" },
                "quality": { "type": "integer", "default": 85 }
              }
            }
          },
          {
            "name": "computer_inspect_region",
            "description": "Crop and upscale a window region at native resolution with optional Korean/English Windows OCR; returns screenshot.id and ocrText.",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (omit for foreground)." },
                "region": { "type": "string", "description": "Preset: 'top_left', 'top_right', 'bottom_left', 'bottom_right', 'top', 'hud_top', 'bottom', 'dialog_bottom', 'subtitle', 'left', 'right', 'center', 'minimap_tr', 'minimap_br', 'minimap_tl', 'minimap_bl', 'full'." },
                "x": { "type": "number", "description": "Custom left (pixels or 0..1; supply x,y,width,height together)." },
                "y": { "type": "number" },
                "width": { "type": "number" },
                "height": { "type": "number" },
                "zoom": { "type": "number", "default": 2.0, "description": "Upscale factor (0.5-4.0)." },
                "include_ocr": { "type": "boolean", "default": true },
                "ocr_lang": { "type": "string" },
                "prefer_wgc": { "type": "boolean", "default": true },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "jpeg" },
                "quality": { "type": "integer", "default": 85 }
              }
            }
          },
          {
            "name": "computer_click",
            "description": "Click UIA element_index/target (needs window_id; UIA-first) or (x,y) via screenshot_id.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Required with element_index or target." },
                "element_index": { "type": "integer" },
                "target": { "type": "object", "properties": { "name": { "type": "string" }, "role": { "type": "string" }, "automationId": { "type": "string" } } },
                "screenshot_id": { "type": "string" },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                "click_count": { "type": "integer", "default": 1 },
                "modifiers": { "type": "array", "items": { "type": "string" }, "description": "ctrl, shift, alt, win." },
                "restore_focus": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              }
            }
          },
          {
            "name": "computer_set_value",
            "description": "Set text via UIA ValuePattern first (element_index or target) with Unicode fallback; sensitive=true forbids clipboard.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer" },
                "target": { "type": "object", "properties": { "name": { "type": "string" }, "role": { "type": "string" }, "automationId": { "type": "string" } } },
                "value": { "type": "string" },
                "sensitive": { "type": "boolean", "default": false },
                "restore_focus": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["window_id", "value"]
            }
          },
          {
            "name": "computer_type",
            "description": "Type literal text into the focused control via Unicode SendInput (Korean/CJK safe). Pass sensitive=true for passwords/tokens to forbid clipboard.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "text": { "type": "string" },
                "method": { "type": "string", "enum": ["auto", "unicode", "clipboard"], "default": "auto" },
                "clear_first": { "type": "boolean", "default": false },
                "press_enter": { "type": "boolean", "default": false },
                "sensitive": { "type": "boolean", "default": false, "description": "Force direct Unicode input; never touch clipboard." },
                "restore_focus": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["text"]
            }
          },
          {
            "name": "computer_press_key",
            "description": "Press a key or '+'-chord (e.g. 'ctrl+s', 'hangul', 'w'). Blocks screen-reader chords unless allow_screen_reader_keys=true.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string" },
                "repeat": { "type": "integer", "default": 1 },
                "hold_ms": { "type": "integer", "default": 0 },
                "scancode": { "type": "boolean", "default": false, "description": "Hardware scan codes for games." },
                "interval_ms": { "type": "integer", "default": 45 },
                "allow_screen_reader_keys": { "type": "boolean", "default": false, "description": "Allow Ctrl+Alt+\\, Insert+*, CapsLock+* only with user permission." },
                "restore_focus": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["key"]
            }
          },
          {
            "name": "computer_hold_key",
            "description": "Hold a key or chord for duration_ms (30-15000, hardware scan codes by default). Blocks screen-reader chords unless allow_screen_reader_keys=true.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string" },
                "duration_ms": { "type": "integer", "default": 500 },
                "scancode": { "type": "boolean", "default": true },
                "allow_screen_reader_keys": { "type": "boolean", "default": false },
                "restore_focus": { "type": "boolean", "default": false },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["key"]
            }
          },
          {
            "name": "computer_mouse_relative",
            "description": "Smoothly move the mouse by relative deltas (dx, dy) for 3D game cameras.",
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": false, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "dx": { "type": "integer" },
                "dy": { "type": "integer", "default": 0 },
                "steps": { "type": "integer", "default": 12 },
                "duration_ms": { "type": "integer", "default": 180 },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["dx"]
            }
          },
          {
            "name": "computer_scroll",
            "description": "Scroll at (x, y) (+scroll_y down, -scroll_y up; +scroll_x right, -scroll_x left; 120 = 1 notch).",
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": false, "openWorldHint": false },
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
            "description": "Drag the mouse smoothly from (from_x, from_y) to (to_x, to_y) in window or screenshot coordinates.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "screenshot_id": { "type": "string" },
                "from_x": { "type": "number" },
                "from_y": { "type": "number" },
                "to_x": { "type": "number" },
                "to_y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                "duration_ms": { "type": "integer", "default": 280 },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["from_x", "from_y", "to_x", "to_y"]
            }
          },
          {
            "name": "computer_secondary_action",
            "description": "Invoke UIA pattern (element_index/target): Invoke, Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, Scroll Up/Down/Left/Right, ScrollIntoView, Focus, Raise, ContextMenu, Increment, Decrement.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer" },
                "target": { "type": "object", "properties": { "name": { "type": "string" }, "role": { "type": "string" }, "automationId": { "type": "string" } } },
                "action": { "type": "string" },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["window_id", "action"]
            }
          },
          {
            "name": "computer_sequence",
            "description": "Execute 1-200 deterministic steps (press_key, hold_key, mouse_relative, click, scroll, type, wait; max 60000ms) in one native call.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "scancode": { "type": "boolean", "default": true },
                "steps": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "type": { "type": "string", "enum": ["press_key", "hold_key", "mouse_relative", "click", "scroll", "type", "wait"] },
                      "key": { "type": "string" },
                      "keys": { "type": "string" },
                      "repeat": { "type": "integer" },
                      "interval_ms": { "type": "integer" },
                      "duration_ms": { "type": "integer" },
                      "hold_ms": { "type": "integer" },
                      "scancode": { "type": "boolean" },
                      "allow_screen_reader_keys": { "type": "boolean" },
                      "x": { "type": "number" },
                      "y": { "type": "number" },
                      "element_index": { "type": "integer" },
                      "target": { "type": "object" },
                      "screenshot_id": { "type": "string" },
                      "dx": { "type": "integer" },
                      "dy": { "type": "integer" },
                      "steps": { "type": "integer" },
                      "button": { "type": "string", "enum": ["left", "right", "middle"] },
                      "click_count": { "type": "integer" },
                      "clicks": { "type": "integer" },
                      "modifiers": { "type": "array", "items": { "type": "string" } },
                      "text": { "type": "string" },
                      "method": { "type": "string", "enum": ["auto", "unicode", "clipboard"] },
                      "clear_first": { "type": "boolean" },
                      "press_enter": { "type": "boolean" },
                      "sensitive": { "type": "boolean" },
                      "ms": { "type": "integer" },
                      "direction": { "type": "string", "enum": ["up", "down", "left", "right"] },
                      "scroll_x": { "type": "integer" },
                      "scroll_y": { "type": "integer" }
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
            "name": "computer_release_inputs",
            "description": "Emergency recovery: immediately cancels active requests and releases all tracked held keys and mouse buttons without waiting on the tool lock.",
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "release_common_modifiers": { "type": "boolean", "default": false, "description": "Also release Left/Right Ctrl, Shift, Alt." }
              }
            }
          },
          {
            "name": "computer_js",
            "description": "Run async JS in persistent Node.js REPL with sky (incl. read_pixels, wait_for_pixels, wait_for, wait_for_change), write(), emitImage(), sleep(). Captures default emit: false.",
            "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": true },
            "inputSchema": {
              "type": "object",
              "properties": {
                "code": { "type": "string", "description": "Async JS cell (top-level await)." },
                "timeout_ms": { "type": "integer", "default": 30000 }
              },
              "required": ["code"]
            }
          },
          {
            "name": "computer_js_reset",
            "description": "Reset the persistent computer_js Node.js REPL worker and clear globalThis without closing desktop apps.",
            "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {}
            }
          },
          {
            "name": "computer_screenshot",
            "description": "Capture the full desktop or a monitor (prefer computer_get_window_state/computer_inspect_region for single windows or under Screen Curtain).",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": false, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "monitor_index": { "type": "integer", "description": "Omit=primary, 0..N-1=specific monitor, -1=all monitors." },
                "grid": { "type": "boolean", "default": false },
                "cursor": { "type": "boolean", "default": true },
                "max_width": { "type": "integer", "default": 1280 },
                "output_path": { "type": "string", "description": "Optional local .png/.jpg/.jpeg path in an allowed user directory." },
                "format": { "type": "string", "enum": ["png", "jpeg"] },
                "quality": { "type": "integer", "default": 85 }
              }
            }
          },
          {
            "name": "computer_wait",
            "description": "Wait ms, window title, UIA target (visible|enabled|gone), or pixel diff (after_screenshot_id -> changed crop).",
            "annotations": { "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false },
            "inputSchema": {
              "type": "object",
              "properties": {
                "ms": { "type": "integer", "default": 500 },
                "wait_for_window_title": { "type": "string" },
                "window_id": { "type": "integer" },
                "target": { "type": "object", "properties": { "name": { "type": "string" }, "role": { "type": "string" }, "automationId": { "type": "string" } } },
                "state": { "type": "string", "enum": ["visible", "enabled", "gone"], "default": "visible" },
                "after_screenshot_id": { "type": "string" },
                "region": { "type": ["string", "object"] },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "width": { "type": "number" },
                "height": { "type": "number" },
                "prefer_wgc": { "type": "boolean", "default": true },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "jpeg" },
                "quality": { "type": "integer", "default": 85 },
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
            await HandleMessageLineAsync(line, tools).ConfigureAwait(false);
        }

        // Stdin EOF: cancel ALL active inflight requests FIRST so no desktop input runs after client disconnect!
        CancelAllActiveRequests();

        Task[] remaining;
        lock (_inflightLock)
        {
            remaining = _inflightTasks.ToArray();
        }
        if (remaining.Length > 0)
        {
            try
            {
                await Task.WhenAny(Task.WhenAll(remaining), Task.Delay(ShutdownDrainTimeoutMs)).ConfigureAwait(false);
            }
            catch { }
        }

        try { _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
    }

    private async Task HandleMessageLineAsync(string line, JsonArray tools)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line);
        }
        catch (Exception ex)
        {
            await WriteErrorResponseAsync(null, -32700, $"Parse error: {ex.Message}").ConfigureAwait(false);
            return;
        }

        if (parsed is not JsonObject req)
        {
            // JSON-RPC 2.0: non-object roots (including batch arrays [...] or primitives) are rejected cleanly with -32600.
            await WriteErrorResponseAsync(
                null,
                -32600,
                "Invalid Request: JSON-RPC message must be a JSON object (batch arrays are not supported).").ConfigureAwait(false);
            return;
        }

        bool hasId = req.TryGetPropertyValue("id", out var rawIdNode);
        JsonNode? id = null;
        if (hasId)
        {
            if (rawIdNode is JsonObject or JsonArray)
            {
                await WriteErrorResponseAsync(null, -32600, "Invalid Request: 'id' must be a string, number, or null.").ConfigureAwait(false);
                return;
            }
            id = rawIdNode?.DeepClone();
        }

        if (!req.TryGetPropertyValue("method", out var methodNode) ||
            methodNode is not JsonValue methodVal ||
            !methodVal.TryGetValue<string>(out var method) ||
            string.IsNullOrWhiteSpace(method))
        {
            await WriteErrorResponseAsync(hasId ? id : null, -32600, "Invalid Request: missing or non-string 'method'.").ConfigureAwait(false);
            return;
        }

        JsonObject? paramsObj = null;
        if (req.TryGetPropertyValue("params", out var rawParams) && rawParams != null)
        {
            if (rawParams is not JsonObject po)
            {
                if (hasId)
                {
                    await WriteErrorResponseAsync(id, -32602, "Invalid params: 'params' must be a JSON object.").ConfigureAwait(false);
                }
                return;
            }
            paramsObj = po;
        }

        try
        {
            if (method == "initialize")
            {
                string? clientProto = null;
                if (paramsObj != null && paramsObj.TryGetPropertyValue("protocolVersion", out var protoNode) && protoNode != null)
                {
                    if (protoNode is not JsonValue protoVal || !protoVal.TryGetValue<string>(out clientProto))
                    {
                        if (hasId)
                            await WriteErrorResponseAsync(id, -32602, "Invalid params: 'protocolVersion' must be a string.").ConfigureAwait(false);
                        return;
                    }
                }

                if (!hasId) return;

                string negotiated = clientProto != null && SupportedProtocolVersions.Contains(clientProto)
                    ? clientProto
                    : LatestSupportedProtocolVersion;

                await WriteResponseAsync(id, new JsonObject
                {
                    ["protocolVersion"] = negotiated,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject()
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
                // Notification: never emit a response.
                return;
            }
            else if (method == "notifications/cancelled")
            {
                if (paramsObj != null && paramsObj.TryGetPropertyValue("requestId", out var reqIdNode) && reqIdNode != null)
                {
                    string? reqKey = NormalizeRequestIdKey(reqIdNode);
                    if (reqKey != null)
                    {
                        CancelActiveRequest(reqKey);
                    }
                }
                return;
            }
            else if (method == "ping")
            {
                if (!hasId) return;
                await WriteResponseAsync(id, new JsonObject()).ConfigureAwait(false);
            }
            else if (method == "tools/list")
            {
                if (!hasId) return;
                await WriteResponseAsync(id, new JsonObject { ["tools"] = tools.DeepClone() }).ConfigureAwait(false);
            }
            else if (method == "resources/list")
            {
                if (!hasId) return;
                await WriteResponseAsync(id, new JsonObject { ["resources"] = new JsonArray() }).ConfigureAwait(false);
            }
            else if (method == "prompts/list")
            {
                if (!hasId) return;
                await WriteResponseAsync(id, new JsonObject { ["prompts"] = new JsonArray() }).ConfigureAwait(false);
            }
            else if (method == "tools/call")
            {
                if (paramsObj == null)
                {
                    if (hasId)
                        await WriteErrorResponseAsync(id, -32602, "Invalid params: tools/call requires a 'params' object.").ConfigureAwait(false);
                    return;
                }

                if (!paramsObj.TryGetPropertyValue("name", out var nameNode) ||
                    nameNode is not JsonValue nameVal ||
                    !nameVal.TryGetValue<string>(out var toolName) ||
                    string.IsNullOrWhiteSpace(toolName))
                {
                    if (hasId)
                        await WriteErrorResponseAsync(id, -32602, "Invalid params: tools/call requires string 'name'.").ConfigureAwait(false);
                    return;
                }

                JsonObject toolArgs;
                if (!paramsObj.TryGetPropertyValue("arguments", out var argsNode) || argsNode == null)
                {
                    toolArgs = new JsonObject();
                }
                else if (argsNode is JsonObject ao)
                {
                    toolArgs = ao;
                }
                else
                {
                    if (hasId)
                        await WriteErrorResponseAsync(id, -32602, "Invalid params: 'arguments' must be a JSON object.").ConfigureAwait(false);
                    return;
                }

                bool isReleaseInputsAlias = string.Equals(toolName, "computer_release_all_inputs", StringComparison.Ordinal);
                if (!KnownToolNames.Contains(toolName) && !isReleaseInputsAlias)
                {
                    if (hasId)
                        await WriteErrorResponseAsync(id, -32602, $"Unknown tool: {toolName}").ConfigureAwait(false);
                    return;
                }

                string reqKey = hasId ? (NormalizeRequestIdKey(id) ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N");
                var cts = new CancellationTokenSource();
                RegisterActiveRequest(reqKey, cts);

                var task = Task.Run(async () =>
                {
                    bool lockHeld = false;
                    try
                    {
                        JsonArray content;
                        bool isError;

                        if (string.Equals(toolName, "computer_release_inputs", StringComparison.Ordinal) || isReleaseInputsAlias)
                        {
                            // Emergency fast-path: cancel all other active requests first, briefly wait up to 300ms
                            // for _toolLock to drain so cancelled input loops can unwind cleanly, then release inputs regardless.
                            int cancelledActiveRequests = CancelAllActiveRequests(except: cts);

                            lockHeld = await _toolLock.WaitAsync(300, cts.Token).ConfigureAwait(false);

                            bool releaseCommonModifiers = GetBool(toolArgs, "release_common_modifiers", false);
                            var (keysReleased, mouseReleased) = _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers);
                            content = new JsonArray();
                            AddText(content, new
                            {
                                status = "ok",
                                keysReleased,
                                mouseButtonsReleased = mouseReleased,
                                releasedCommonModifiers = releaseCommonModifiers,
                                cancelledActiveRequests
                            });
                            isError = false;
                        }
                        else if (LockFreeReadOnlyTools.Contains(toolName))
                        {
                            (content, isError) = await DispatchToolAsync(toolName, toolArgs, cts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await _toolLock.WaitAsync(cts.Token).ConfigureAwait(false);
                            lockHeld = true;
                            _emergencyStopReason = null;
                            using var emergencyScope = EmergencyStopTools.Contains(toolName)
                                ? _emergencyStop.EnterActiveScope()
                                : null;
                            (content, isError) = await DispatchToolAsync(toolName, toolArgs, cts.Token).ConfigureAwait(false);
                        }

                        if (hasId)
                        {
                            await WriteResponseAsync(id, new JsonObject
                            {
                                ["content"] = content,
                                ["isError"] = isError
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (UnknownToolException uex)
                    {
                        if (hasId)
                            await WriteErrorResponseAsync(id, -32602, uex.Message).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (hasId)
                        {
                            string cancelMsg = _emergencyStopReason ?? "Request cancelled.";
                            var cancelText = JsonSerializer.Serialize(new
                            {
                                status = "cancelled",
                                code = ComputerUseErrorCodes.Interrupted,
                                operation = toolName,
                                outcome = "unknown",
                                message = cancelMsg
                            }, JsonOpts);
                            await WriteResponseAsync(id, new JsonObject
                            {
                                ["content"] = new JsonArray
                                {
                                    new JsonObject { ["type"] = "text", ["text"] = cancelText }
                                },
                                ["isError"] = true
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (SequenceExecutionException seqEx)
                    {
                        if (hasId)
                        {
                            var errInfo = ComputerUseErrorClassifier.Classify(seqEx, toolName);
                            var errText = JsonSerializer.Serialize(new
                            {
                                status = "error",
                                code = errInfo.Code,
                                operation = errInfo.Operation,
                                outcome = errInfo.Outcome,
                                message = seqEx.Message,
                                stepsExecuted = seqEx.StepsExecuted,
                                failedStepIndex = seqEx.FailedStepIndex
                            }, JsonOpts);
                            await WriteResponseAsync(id, new JsonObject
                            {
                                ["content"] = new JsonArray
                                {
                                    new JsonObject { ["type"] = "text", ["text"] = errText }
                                },
                                ["isError"] = true
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (hasId)
                        {
                            var errInfo = ComputerUseErrorClassifier.Classify(ex, toolName);
                            var errText = JsonSerializer.Serialize(new
                            {
                                status = "error",
                                code = errInfo.Code,
                                operation = errInfo.Operation,
                                outcome = errInfo.Outcome,
                                message = ex.Message
                            }, JsonOpts);
                            await WriteResponseAsync(id, new JsonObject
                            {
                                ["content"] = new JsonArray
                                {
                                    new JsonObject { ["type"] = "text", ["text"] = errText }
                                },
                                ["isError"] = true
                            }).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        if (lockHeld)
                        {
                            try { _toolLock.Release(); } catch (ObjectDisposedException) { }
                        }
                        UnregisterActiveRequest(reqKey, cts);
                        cts.Dispose();
                    }
                });

                TrackInflight(task);
            }
            else if (hasId)
            {
                await WriteErrorResponseAsync(id, -32601, $"Method not found: {method}").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (hasId)
            {
                await WriteErrorResponseAsync(id, -32603, $"Internal error: {ex.Message}").ConfigureAwait(false);
            }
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
            _ = t.Exception;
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

    private async Task WriteErrorResponseAsync(JsonNode? id, int code, string message)
    {
        var errObj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        await WriteRawJsonAsync(errObj).ConfigureAwait(false);
    }

    private async Task WriteRawJsonAsync(JsonObject obj)
    {
        if (_stdoutBroken) return;
        string json = obj.ToJsonString(RawNodeOpts);
        try
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            _stdoutBroken = true;
            return;
        }

        try
        {
            if (_stdoutBroken) return;
            await Console.Out.WriteLineAsync(json).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _stdoutBroken = true;
        }
        finally
        {
            try { _writeLock.Release(); } catch (ObjectDisposedException) { }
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
                var (launched, method, wins) = await _svc.Windows.LaunchAppAsync(app, arguments, waitMs, ct).ConfigureAwait(false);
                isError = !launched;
                if (launched)
                {
                    AddText(content, new
                    {
                        status = "ok",
                        launched = true,
                        launchMethod = method,
                        windows = wins
                    });
                }
                else
                {
                    AddText(content, new
                    {
                        status = "error",
                        code = ComputerUseErrorCodes.NativeError,
                        operation = "computer_launch_app",
                        outcome = "none",
                        message = $"Failed to launch app '{app}' via {method}.",
                        launched = false,
                        launchMethod = method,
                        windows = wins
                    });
                }
                break;
            }

            case "computer_list_windows":
            {
                string? query = GetString(args, "query");
                int? pid = GetNullableInt(args, "pid");
                bool includeMinimized = GetBool(args, "include_minimized", true);
                bool includeSystemOverlays = GetBool(args, "include_system_overlays", false);
                var wins = _svc.Windows.ListWindows(query, pid, includeMinimized, includeSystemOverlays);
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
                bool incBounds = GetBool(args, "include_bounds", false);
                bool incOcr = GetBool(args, "include_ocr", false);
                string? ocrLang = GetString(args, "ocr_lang");
                bool annotate = GetBool(args, "annotate", false);
                bool incPopups = GetBool(args, "include_popups", true);
                bool preferWgc = GetBool(args, "prefer_wgc", true);
                int maxEl = GetInt(args, "max_elements", UiaEngine.DefaultMaxElements);
                int maxW = GetInt(args, "max_width", ScreenCapture.DefaultWindowMaxWidth);
                string? format = GetString(args, "format");
                int quality = GetInt(args, "quality", 85);
                PixelRect? cropRegion = GetPixelRect(args, "region");

                var state = await _svc.GetWindowStateAsync(
                    winId, incShot, incText, incOcr, annotate, maxEl, maxW,
                    includePopups: incPopups, preferWgc: preferWgc, format: format, quality: quality,
                    ct: ct, ocrLanguage: ocrLang, includeBounds: incBounds, cropRegion: cropRegion).ConfigureAwait(false);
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
                string? ocrLang = GetString(args, "ocr_lang");
                bool preferWgc = GetBool(args, "prefer_wgc", true);
                string? format = GetString(args, "format");
                int quality = GetInt(args, "quality", 85);

                var res = await _svc.InspectRegionAsync(
                    winId, region, x, y, w, h, zoom, incOcr, preferWgc, format, quality,
                    ct: ct, ocrLanguage: ocrLang).ConfigureAwait(false);
                AddText(content, res);
                if (res.Screenshot != null)
                    AppendScreenshotImages(content, new List<ScreenshotInfo> { res.Screenshot });
                break;
            }

            case "computer_click":
            {
                long? winId = GetNullableLong(args, "window_id");
                int? elIdx = GetNullableInt(args, "element_index");
                var target = GetTargetSelector(args, "target");
                double? x = GetNullableDouble(args, "x");
                double? y = GetNullableDouble(args, "y");
                string? ssId = GetString(args, "screenshot_id");
                string button = GetString(args, "button") ?? "left";
                int clicks = GetInt(args, "click_count", GetInt(args, "clicks", 1));
                var mods = GetStringList(args, "modifiers");
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.ClickAsync(
                    winId, elIdx, x, y, ssId, button, clicks, mods, refresh, settleMs, ct,
                    restoreFocus: restoreFocus, target: target).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_set_value":
            {
                long winId = GetRequiredLong(args, "window_id");
                int? elIdx = GetNullableInt(args, "element_index");
                var target = GetTargetSelector(args, "target");
                string val = GetRequiredString(args, "value");
                bool sensitive = GetBool(args, "sensitive", false);
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.SetValueAsync(
                    winId, elIdx, val, refresh, settleMs, ct,
                    sensitive: sensitive, restoreFocus: restoreFocus, target: target).ConfigureAwait(false);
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
                bool sensitive = GetBool(args, "sensitive", false);
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.TypeTextAsync(
                    winId, text, method, clearFirst, pressEnter, refresh, settleMs, ct,
                    sensitive: sensitive, restoreFocus: restoreFocus).ConfigureAwait(false);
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
                bool allowSr = GetBool(args, "allow_screen_reader_keys", false);
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.PressKeyAsync(
                    winId, key, repeat, holdMs, scancode, intervalMs, refresh, settleMs, ct,
                    allowScreenReaderKeys: allowSr, restoreFocus: restoreFocus).ConfigureAwait(false);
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
                bool allowSr = GetBool(args, "allow_screen_reader_keys", false);
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.HoldKeyAsync(
                    winId, key, durationMs, scancode, refresh, settleMs, ct,
                    allowScreenReaderKeys: allowSr, restoreFocus: restoreFocus).ConfigureAwait(false);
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
                int settleMs = GetInt(args, "settle_ms", 180);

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
                int? elIdx = GetNullableInt(args, "element_index");
                var target = GetTargetSelector(args, "target");
                string action = GetRequiredString(args, "action");
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.PerformSecondaryActionAsync(winId, elIdx, action, refresh, settleMs, ct, target: target).ConfigureAwait(false);
                AddText(content, res);
                if (res.RefreshedState != null)
                    AppendScreenshotImages(content, res.RefreshedState.Screenshots);
                break;
            }

            case "computer_sequence":
            {
                long? winId = GetNullableLong(args, "window_id");
                bool scancode = GetBool(args, "scancode", true);
                if (!args.TryGetPropertyValue("steps", out var stepsNode) || stepsNode is not JsonArray steps)
                    throw new ArgumentException("Missing required 'steps' array.");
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

                var imageBlocks = new List<JsonObject>();
                var imageWarnings = new List<string>();

                // Only attach validated inline images when eval succeeded.
                if (evalRes.Ok && evalRes.ImagePaths.Count > 0)
                {
                    foreach (var imgPath in evalRes.ImagePaths)
                    {
                        if (imageBlocks.Count >= MaxInlineImagesPerResponse)
                        {
                            imageWarnings.Add($"Reached maximum of {MaxInlineImagesPerResponse} inline images per response; skipped '{Path.GetFileName(imgPath)}'.");
                            break;
                        }

                        if (TryLoadValidatedImageBlock(imgPath, out var block, out var warn))
                        {
                            imageBlocks.Add(block!);
                        }
                        else if (!string.IsNullOrWhiteSpace(warn))
                        {
                            imageWarnings.Add(warn);
                        }
                    }
                }

                var allWarnings = new List<string>(evalRes.Warnings);
                allWarnings.AddRange(imageWarnings);

                if (!evalRes.Ok)
                {
                    isError = true;
                    if (evalRes.Cancelled)
                    {
                        AddText(content, new
                        {
                            status = "cancelled",
                            code = ComputerUseErrorCodes.Interrupted,
                            operation = "computer_js",
                            outcome = "unknown",
                            output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                            message = _emergencyStopReason ?? evalRes.Error ?? "JS execution cancelled.",
                            emittedImages = 0,
                            warnings = allWarnings.Count > 0 ? allWarnings : null
                        });
                    }
                    else
                    {
                        AddText(content, new
                        {
                            status = "error",
                            code = evalRes.ErrorCode ?? ComputerUseErrorCodes.JsError,
                            operation = evalRes.ErrorOperation ?? "computer_js",
                            outcome = evalRes.ErrorOutcome ?? "unknown",
                            output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                            message = evalRes.Error ?? "JS execution failed",
                            emittedImages = 0,
                            warnings = allWarnings.Count > 0 ? allWarnings : null
                        });
                    }
                }
                else
                {
                    AddText(content, new
                    {
                        status = "ok",
                        output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                        value = evalRes.Value,
                        emittedImages = imageBlocks.Count,
                        warnings = allWarnings.Count > 0 ? allWarnings : null
                    });
                    foreach (var blk in imageBlocks)
                        content.Add(blk);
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
                int maxW = GetInt(args, "max_width", ScreenCapture.DefaultDesktopMaxWidth);
                string? outPath = GetString(args, "output_path");
                // Pass nullable format so output_path extension auto-matching & contradiction checks work cleanly!
                string? format = GetString(args, "format");
                int quality = GetInt(args, "quality", 85);

                var curtain = _svc.Windows.DetectScreenCurtain();
                var shot = _svc.Capture.CaptureDesktop(
                    _svc.State, monIdx, grid, cursor, maxW, outPath, format, quality,
                    screenCurtainActive: curtain != null);
                var monitors = _svc.Capture.ListMonitors();
                string? warning = curtain != null
                    ? $"{curtain.Provider} Screen Curtain ({curtain.Process}) is active, so full-desktop capture sees the black privacy curtain. Use computer_get_window_state to inspect individual windows privately without disabling Screen Curtain."
                    : null;
                AddText(content, new { status = "ok", screenshot = shot, monitors, screenCurtain = curtain, warning });
                AppendScreenshotImages(content, new List<ScreenshotInfo> { shot });
                break;
            }

            case "computer_wait":
            {
                long? winId = GetNullableLong(args, "window_id");
                string? afterId = GetString(args, "after_screenshot_id") ?? GetString(args, "after_id");
                var target = GetTargetSelector(args, "target");
                int timeoutMs = GetInt(args, "timeout_ms", 5000);

                if (!string.IsNullOrWhiteSpace(afterId) && target != null)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArgument,
                        "computer_wait",
                        "none",
                        "Provide either after_screenshot_id OR target for computer_wait, not both.");
                }

                if (!string.IsNullOrWhiteSpace(afterId))
                {
                    string? region = null;
                    double? x = GetNullableDouble(args, "x");
                    double? y = GetNullableDouble(args, "y");
                    double? w = GetNullableDouble(args, "width");
                    double? h = GetNullableDouble(args, "height");
                    if (args.TryGetPropertyValue("region", out var regNode) && regNode != null)
                    {
                        if (regNode is JsonValue rv && rv.TryGetValue<string>(out var rStr))
                        {
                            region = rStr;
                        }
                        else if (regNode is JsonObject ro)
                        {
                            x = GetRequiredDouble(ro, "x");
                            y = GetRequiredDouble(ro, "y");
                            w = GetRequiredDouble(ro, "width");
                            h = GetRequiredDouble(ro, "height");
                        }
                        else
                        {
                            throw new ArgumentException("Parameter 'region' must be a preset string or {x, y, width, height} object.");
                        }
                    }

                    string? format = GetString(args, "format");
                    int quality = GetInt(args, "quality", 85);
                    bool preferWgc = GetBool(args, "prefer_wgc", true);

                    var changeRes = await _svc.WaitForChangeAsync(
                        winId, afterId, region, x, y, w, h, timeoutMs, preferWgc, format, quality,
                        throwOnTimeout: false, ct: ct).ConfigureAwait(false);
                    AddText(content, changeRes);
                    if (changeRes.Screenshot != null)
                        AppendScreenshotImages(content, new List<ScreenshotInfo> { changeRes.Screenshot });
                }
                else if (target != null)
                {
                    string state = GetString(args, "state") ?? "visible";
                    var elRes = await _svc.WaitForElementAsync(
                        winId, target, state, timeoutMs, throwOnTimeout: false, ct: ct).ConfigureAwait(false);
                    AddText(content, elRes);
                }
                else
                {
                    int ms = GetInt(args, "ms", 500);
                    string? title = GetString(args, "wait_for_window_title");
                    var res = await _svc.WaitForAsync(ms, title, timeoutMs, ct).ConfigureAwait(false);
                    AddText(content, res);
                }
                break;
            }

            default:
                throw new UnknownToolException(name);
        }

        return (content, isError);
    }

    internal static bool TryDetectImageMimeType(ReadOnlySpan<byte> bytes, out string mimeType)
    {
        if (bytes.Length >= 4 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            mimeType = "image/png";
            return true;
        }
        if (bytes.Length >= 3 &&
            bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            mimeType = "image/jpeg";
            return true;
        }
        mimeType = "";
        return false;
    }

    private static bool TryLoadValidatedImageBlock(string imgPath, out JsonObject? block, out string? warning)
    {
        block = null;
        warning = null;

        try
        {
            if (HasForbiddenReparsePointInPath(imgPath))
            {
                warning = $"Skipped image '{Path.GetFileName(imgPath)}': symlink or forbidden reparse point detected.";
                return false;
            }

            using var fs = new FileStream(imgPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length <= 0)
            {
                warning = $"Skipped empty image file '{Path.GetFileName(imgPath)}'.";
                return false;
            }
            if (fs.Length > MaxInlineImageBytes)
            {
                warning = $"Skipped image '{Path.GetFileName(imgPath)}' ({fs.Length} bytes) exceeding {MaxInlineImageBytes / (1024 * 1024)} MB per-image cap.";
                return false;
            }

            byte[] bytes = new byte[fs.Length];
            int totalRead = 0;
            while (totalRead < bytes.Length)
            {
                int n = fs.Read(bytes, totalRead, bytes.Length - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }
            if (totalRead != bytes.Length)
                Array.Resize(ref bytes, totalRead);

            if (!TryDetectImageMimeType(bytes, out string mimeType))
            {
                warning = $"Skipped '{Path.GetFileName(imgPath)}': invalid magic bytes (only PNG and JPEG are permitted).";
                return false;
            }

            block = new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(bytes),
                ["mimeType"] = mimeType
            };
            return true;
        }
        catch (Exception ex)
        {
            warning = $"Failed to read image '{Path.GetFileName(imgPath)}': {ex.Message}";
            return false;
        }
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
        int attached = 0;
        var warnings = new List<string>();

        foreach (var shot in shots)
        {
            if (shot.ImageBytes == null || shot.ImageBytes.Length == 0) continue;

            if (attached >= MaxInlineImagesPerResponse)
            {
                warnings.Add($"Reached maximum of {MaxInlineImagesPerResponse} inline images per tool response; skipped screenshot '{shot.Id}'.");
                break;
            }

            if (shot.ImageBytes.Length > MaxInlineImageBytes)
            {
                warnings.Add($"Skipped inline screenshot '{shot.Id}' ({shot.ImageBytes.Length} bytes) exceeding {MaxInlineImageBytes / (1024 * 1024)} MB cap.");
                continue;
            }

            if (!TryDetectImageMimeType(shot.ImageBytes, out string actualMime))
            {
                warnings.Add($"Skipped inline screenshot '{shot.Id}': invalid PNG/JPEG magic bytes.");
                continue;
            }

            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(shot.ImageBytes),
                ["mimeType"] = actualMime
            });
            attached++;
        }

        if (warnings.Count > 0)
        {
            AddText(content, new { imageWarnings = warnings });
        }
    }

    // --- Safe exact JSON argument parsers (TryGetValue<int|long|double|string|bool>) ---

    private static string? GetString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val && val.TryGetValue<string>(out var s)) return s;
        throw new ArgumentException($"Parameter '{key}' must be a string.");
    }

    private static string GetRequiredString(JsonObject obj, string key) =>
        GetString(obj, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

    private static bool GetBool(JsonObject obj, string key, bool fallback)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return fallback;
        if (node is JsonValue val && val.TryGetValue<bool>(out var b)) return b;
        throw new ArgumentException($"Parameter '{key}' must be a boolean.");
    }

    private static int GetInt(JsonObject obj, string key, int fallback) =>
        GetNullableInt(obj, key) ?? fallback;

    private static int GetRequiredInt(JsonObject obj, string key) =>
        GetNullableInt(obj, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

    private static int? GetNullableInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue && Math.Truncate(d) == d)
                return (int)d;
        }
        throw new ArgumentException($"Parameter '{key}' must be an integer.");
    }

    private static long GetRequiredLong(JsonObject obj, string key) =>
        GetNullableLong(obj, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

    private static long? GetNullableLong(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= long.MinValue && d <= long.MaxValue && Math.Truncate(d) == d)
                return (long)d;
        }
        throw new ArgumentException($"Parameter '{key}' must be a 64-bit integer.");
    }

    private static double GetRequiredDouble(JsonObject obj, string key) =>
        GetNullableDouble(obj, key) ?? throw new ArgumentException($"Missing required parameter '{key}'.");

    private static double? GetNullableDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
        }
        throw new ArgumentException($"Parameter '{key}' must be a finite number.");
    }

    private static UiaTargetSelector? GetTargetSelector(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is not JsonObject to)
            throw new ArgumentException($"Parameter '{key}' must be an object with name, role, or automationId.");

        string? name = GetString(to, "name");
        string? role = GetString(to, "role");
        string? autoId = GetString(to, "automationId") ?? GetString(to, "automation_id");

        if (name != null && name.Length == 0)
            throw new ArgumentException("target.name must not be empty.");
        if (role != null && string.IsNullOrWhiteSpace(role))
            throw new ArgumentException("target.role must not be empty.");
        if (autoId != null && autoId.Length == 0)
            throw new ArgumentException("target.automationId must not be empty.");

        var selector = new UiaTargetSelector { Name = name, Role = role, AutomationId = autoId };
        if (!selector.HasAnyCriterion)
            throw new ArgumentException("target must specify at least one of name, role, or automationId.");
        return selector;
    }

    private static PixelRect? GetPixelRect(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is not JsonObject ro)
            throw new ArgumentException($"Parameter '{key}' must be an object {{x, y, width, height}}.");

        int x = GetRequiredInt(ro, "x");
        int y = GetRequiredInt(ro, "y");
        int w = GetRequiredInt(ro, "width");
        int h = GetRequiredInt(ro, "height");
        if (x < 0 || y < 0 || w <= 0 || h <= 0)
            throw new ArgumentException($"Parameter '{key}' requires x >= 0, y >= 0, width > 0, and height > 0.");
        return new PixelRect(x, y, w, h);
    }

    private static List<string>? GetStringList(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is not JsonArray arr)
            throw new ArgumentException($"Parameter '{key}' must be an array of strings.");

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item == null) continue;
            if (item is JsonValue val && val.TryGetValue<string>(out var s))
                list.Add(s);
            else
                throw new ArgumentException($"Parameter '{key}' elements must be strings.");
        }
        return list;
    }

    private void RegisterActiveRequest(string reqKey, CancellationTokenSource cts)
    {
        lock (_activeReqLock)
        {
            if (!_activeRequests.TryGetValue(reqKey, out var list))
            {
                list = new List<CancellationTokenSource>(1);
                _activeRequests[reqKey] = list;
            }
            list.Add(cts);
        }
    }

    private void UnregisterActiveRequest(string reqKey, CancellationTokenSource cts)
    {
        lock (_activeReqLock)
        {
            if (_activeRequests.TryGetValue(reqKey, out var list))
            {
                list.Remove(cts);
                if (list.Count == 0)
                    _activeRequests.Remove(reqKey);
            }
        }
    }

    private void CancelActiveRequest(string reqKey)
    {
        List<CancellationTokenSource>? targets = null;
        lock (_activeReqLock)
        {
            if (_activeRequests.TryGetValue(reqKey, out var list) && list.Count > 0)
                targets = new List<CancellationTokenSource>(list);
        }
        if (targets == null) return;
        foreach (var cts in targets)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private int CancelAllActiveRequests(CancellationTokenSource? except = null)
    {
        var targets = new List<CancellationTokenSource>();
        lock (_activeReqLock)
        {
            foreach (var list in _activeRequests.Values)
            {
                foreach (var cts in list)
                {
                    if (!ReferenceEquals(cts, except))
                        targets.Add(cts);
                }
            }
        }
        int cancelled = 0;
        foreach (var cts in targets)
        {
            try
            {
                cts.Cancel();
                cancelled++;
            }
            catch { }
        }
        return cancelled;
    }

    private static bool HasForbiddenReparsePointInPath(string fullFilePath)
    {
        if (ScreenCapture.IsForbiddenReparsePoint(fullFilePath))
            return true;

        string? dir = Path.GetDirectoryName(fullFilePath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (ScreenCapture.IsForbiddenReparsePoint(dir))
                return true;
            string? parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                break;
            dir = parent;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancelAllActiveRequests();
        _emergencyStop.Dispose();
        try { _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
        _repl.Dispose();
        _toolLock.Dispose();
        _writeLock.Dispose();
    }
}
