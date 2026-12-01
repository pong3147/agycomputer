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
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _toolLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new();
    private readonly object _inflightLock = new();
    private readonly HashSet<Task> _inflightTasks = new();
    private volatile bool _stdoutBroken;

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
        "computer_release_all_inputs",
        "computer_js",
        "computer_js_reset",
        "computer_screenshot",
        "computer_wait"
    };

    private sealed class UnknownToolException : Exception
    {
        public UnknownToolException(string toolName) : base($"Unknown tool: {toolName}") { }
    }

    public McpServer(ComputerUseService svc)
    {
        _svc = svc;
        _repl = new JsReplHost(svc);
    }

    internal static JsonArray BuildToolList()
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
            "description": "Launch a verified Windows app by canonical app id from computer_list_apps (Start Menu / Store AUMID) or an explicit local non-interpreter .exe path (blocks scripts/shells/UNC paths), wait asynchronously (cancellable) for its attributed window(s), and return launched status and opened window(s).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "app": { "type": "string", "description": "Canonical app id from computer_list_apps, or verified local .exe path (e.g. 'notepad.exe')." },
                "arguments": { "type": "string", "description": "Optional command-line arguments when launching a local .exe." },
                "wait_ms": { "type": "integer", "default": 3000, "description": "Max milliseconds to wait for the app window to appear (default: 3000)." }
              },
              "required": ["app"]
            }
          },
          {
            "name": "computer_list_windows",
            "description": "List currently open, visible, non-cloaked targetable Windows desktop windows with id (HWND), app, displayName, pid, title, bounds, minimized/foreground/isElevated/isSystemOverlay state, ownerWindowId, and top-level screenCurtain detection status (Sense Reader / NVDA). Read-only and non-intrusive.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Optional substring filter on title, displayName, or app." },
                "pid": { "type": "integer", "description": "Optional process ID filter (matches unwrapped UWP app PIDs too)." },
                "include_minimized": { "type": "boolean", "default": true },
                "include_system_overlays": { "type": "boolean", "default": false, "description": "Include Windows system overlays such as Toast notifications, Quick Settings, system tray, and untitled modal alerts (default: false)." }
              }
            }
          },
          {
            "name": "computer_get_window",
            "description": "Rehydrate and verify a previously returned window by its numeric window_id (checks it still exists and returns fresh bounds, title, foreground, and isElevated state).",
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
            "description": "Restore (if minimized) and bring an open, visible, responsive window to the foreground, reporting accurate isForeground status. Fails cleanly on hung, hidden, or cloaked windows.",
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
            "description": "Non-intrusively capture a point-in-time snapshot of a specific window (or foreground window if omitted) without stealing focus or moving the mouse. Uses 3-tier occluded-safe capture (WGC -> PrintWindow -> occlusion-gated screen fallback; never runs CopyFromScreen under Screen Curtain or full occlusion), returns inline MCP images with screenshots[].id, UIA v3 indexed accessibility tree ([0..N], password-redacted [password], focusedElement, selectedElements, selectedText, documentText), optional clean pre-annotation lossless Korean/English Windows OCR, imeState, screenCurtain status, and warnings.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (recommended). Omit to inspect the current foreground window." },
                "include_screenshot": { "type": "boolean", "default": true, "description": "Capture occluded-safe window screenshot (+ optional owned popups/menus) and return inline images with screenshots[].id (default: true)." },
                "include_text": { "type": "boolean", "default": true, "description": "Capture UIA3 accessibility tree with sequential [element_index] ids (default: true). Set false for games/canvas to save latency." },
                "include_ocr": { "type": "boolean", "default": false, "description": "Run built-in Windows OCR on the clean pre-annotation lossless screenshot." },
                "ocr_lang": { "type": "string", "description": "Optional BCP-47 OCR language tag (e.g. 'ko-KR', 'ko', 'en-US'). Defaults to Korean ('ko-KR') when installed, else user profile language." },
                "annotate": { "type": "boolean", "default": false, "description": "Overlay subtle numbered [idx] Set-of-Marks badges on interactive UIA elements (OCR still runs on clean pre-annotation pixels)." },
                "include_popups": { "type": "boolean", "default": true, "description": "Also capture owned/transient popups and menus attached to the target window (default: true)." },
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
            "description": "Crop a specific region of a window at FULL native physical resolution (via WGC/PrintWindow without stealing focus; never runs CopyFromScreen under Screen Curtain or full occlusion), upscale with aspect-preserving zoom (<=2200px), run built-in Korean/English Windows OCR on the lossless crop, and return camelCase metadata (screenshot.id, ocr, ocrText, ocrLanguage, screenCurtain, warnings) plus inline zoomed image.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (omit for foreground window)." },
                "region": { "type": "string", "description": "Strict named preset: 'top_left', 'top_right', 'bottom_left', 'bottom_right', 'top', 'hud_top', 'bottom', 'dialog_bottom', 'subtitle', 'left', 'right', 'center', 'minimap_tr', 'minimap_br', 'minimap_tl', 'minimap_bl', 'full'." },
                "x": { "type": "number", "description": "Custom region left (pixels or normalized 0.0-1.0 when all four x,y,width,height <= 1.0). All four custom values must be supplied together." },
                "y": { "type": "number", "description": "Custom region top." },
                "width": { "type": "number", "description": "Custom region width." },
                "height": { "type": "number", "description": "Custom region height." },
                "zoom": { "type": "number", "default": 2.0, "description": "Aspect-preserving upscale factor (0.5-4.0, default: 2.0)." },
                "include_ocr": { "type": "boolean", "default": true, "description": "Run Korean/English Windows OCR on the lossless zoomed crop (default: true)." },
                "ocr_lang": { "type": "string", "description": "Optional BCP-47 OCR language tag (e.g. 'ko-KR', 'en-US')." },
                "prefer_wgc": { "type": "boolean", "default": true },
                "format": { "type": "string", "enum": ["png", "jpeg"], "default": "png", "description": "Image encoding format ('png' or 'jpeg')." },
                "quality": { "type": "integer", "default": 85, "description": "JPEG quality (30-100, default: 85) when format is 'jpeg'." }
              }
            }
          },
          {
            "name": "computer_click",
            "description": "Click an indexed UIA element (requires window_id; validates live RuntimeId/TTL, attempts pure UIA Invoke/Toggle/Select/Expand FIRST without stealing focus — works offscreen and privately under Sense Reader Screen Curtain) OR click coordinates via screenshot_id (screenshots[].id / screenshot.id). Direct-clicks owned popups without dismissing menus, skips click-through overlays, rejects elevated UIPI targets and occluded/Screen Curtain physical clicks, and returns postActionSummary.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer", "description": "Target window id (required when using element_index)." },
                "element_index": { "type": "integer", "description": "Element index [N] from the latest computer_get_window_state accessibility tree (requires window_id)." },
                "screenshot_id": { "type": "string", "description": "Image id from screenshots[].id (computer_get_window_state) or screenshot.id (computer_inspect_region / computer_screenshot)." },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                "click_count": { "type": "integer", "default": 1 },
                "modifiers": { "type": "array", "items": { "type": "string" }, "description": "Optional validated modifier keys: ctrl, shift, alt, win (and left/right variants)." },
                "restore_focus": { "type": "boolean", "default": false, "description": "If true, restore focus to whichever window was active before this action." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              }
            }
          },
          {
            "name": "computer_set_value",
            "description": "Replace the text/value of an indexed editable UIA element directly via UIA ValuePattern FIRST without stealing focus (instant, Korean/Unicode-safe, clipboard-free, Screen Curtain compatible). Falls back to verified-focus + editable-control + direct Unicode typing (never touches clipboard; verifies live UIA focus before Ctrl+A/Backspace).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "element_index": { "type": "integer" },
                "value": { "type": "string" },
                "sensitive": { "type": "boolean", "default": false, "description": "Mark input as sensitive (password/token/OTP); strictly forbids clipboard usage." },
                "restore_focus": { "type": "boolean", "default": false, "description": "If true, restore focus to whichever window was active before this action." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["window_id", "element_index", "value"]
            }
          },
          {
            "name": "computer_type",
            "description": "Type literal text into the focused element of a verified foreground window using Win32 SendInput KEYEVENTF_UNICODE (Korean/CJK/surrogate-pair safe). Pass sensitive=true for passwords/tokens to strictly forbid clipboard usage. In auto mode, avoids clobbering rich/OLE/oversized clipboards, uses an HWND_MESSAGE owner, and attaches Win+V/Cloud Clipboard exclusion flags.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "text": { "type": "string" },
                "method": { "type": "string", "enum": ["auto", "unicode", "clipboard"], "default": "auto" },
                "clear_first": { "type": "boolean", "default": false },
                "press_enter": { "type": "boolean", "default": false },
                "sensitive": { "type": "boolean", "default": false, "description": "Mark text as sensitive (password/token/OTP); forces direct Unicode SendInput and NEVER touches the clipboard." },
                "restore_focus": { "type": "boolean", "default": false, "description": "If true, restore focus to whichever window was active before this action." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["text"]
            }
          },
          {
            "name": "computer_press_key",
            "description": "Press a key or '+'-separated key chord via Win32 SendInput into a verified foreground window (60s total duration cap, cancellable). Supports standard names ('ctrl+s', 'ctrl++', 'hangul', 'hanja', 'enter', 'esc', 'up', 'w') and X11 keysyms. Blocks Sense Reader Screen Curtain toggle (Ctrl+Alt+\\) and NVDA/Sense Reader Insert+*/CapsLock+* chords unless allow_screen_reader_keys=true.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string" },
                "repeat": { "type": "integer", "default": 1 },
                "hold_ms": { "type": "integer", "default": 0, "description": "Duration in ms to hold key before release (0 = default: 15ms desktop / 65ms when scancode=true)." },
                "scancode": { "type": "boolean", "default": false, "description": "Send pure hardware scan code (KEYEVENTF_SCANCODE, wVk=0) for games (DirectInput/RawInput/Unity/Unreal)." },
                "interval_ms": { "type": "integer", "default": 45, "description": "Delay between repeats (ms)." },
                "allow_screen_reader_keys": { "type": "boolean", "default": false, "description": "Allow blocked screen-reader chords (Ctrl+Alt+\\, Insert+*, CapsLock+*). Set true ONLY with explicit user permission." },
                "restore_focus": { "type": "boolean", "default": false, "description": "If true, restore focus to whichever window was active before this action." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["key"]
            }
          },
          {
            "name": "computer_hold_key",
            "description": "Continuously hold a single key or chord (e.g. 'w', 'shift+w', 'left', 'space') for duration_ms using hardware scan codes by default (cancellable, auto-releases on cancel/exit). Blocks Sense Reader/NVDA chords unless allow_screen_reader_keys=true.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "key": { "type": "string", "description": "Key or chord to hold (e.g. 'w', 'shift+w', 'up')." },
                "duration_ms": { "type": "integer", "default": 500, "description": "Hold duration in ms (30-15000, default: 500)." },
                "scancode": { "type": "boolean", "default": true, "description": "Use hardware scan codes (default: true for game compatibility)." },
                "allow_screen_reader_keys": { "type": "boolean", "default": false, "description": "Allow blocked screen-reader chords (Ctrl+Alt+\\, Insert+*, CapsLock+*). Set true ONLY with explicit user permission." },
                "restore_focus": { "type": "boolean", "default": false, "description": "If true, restore focus to whichever window was active before this action." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["key"]
            }
          },
          {
            "name": "computer_mouse_relative",
            "description": "Move the mouse by relative pixel deltas (dx, dy) without absolute cursor positioning, smoothly interpolated over steps (cancellable, UIPI & Screen Curtain checked). Built for turning 3D game cameras.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "dx": { "type": "integer", "description": "Horizontal relative movement (+ right, - left)." },
                "dy": { "type": "integer", "default": 0, "description": "Vertical relative movement (+ down, - up)." },
                "steps": { "type": "integer", "default": 12, "description": "Interpolation steps (1-120)." },
                "duration_ms": { "type": "integer", "default": 180, "description": "Total duration of smooth turn (ms)." },
                "refresh": { "type": "string", "enum": ["none", "text", "screenshot", "both"], "default": "none" },
                "settle_ms": { "type": "integer", "default": 180 }
              },
              "required": ["dx"]
            }
          },
          {
            "name": "computer_scroll",
            "description": "Scroll vertically and/or horizontally at a coordinate in a window (cancellable, UIPI/occlusion/Screen Curtain checked). Positive scroll_y scrolls DOWN, negative scrolls UP; positive scroll_x scrolls RIGHT, negative scrolls LEFT (120 = 1 notch).",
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
            "description": "Smoothly drag the mouse from (from_x, from_y) to (to_x, to_y) in window-relative or screenshot coordinates (cancellable; verifies UIPI, Screen Curtain, and occlusion at both start and destination).",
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
            "description": "Invoke a native Windows UI Automation control pattern on an indexed element WITHOUT stealing focus when pure UIA succeeds (Screen Curtain safe): Invoke, Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, Scroll Up, Scroll Down, Scroll Left, Scroll Right, ScrollIntoView, Focus, Raise (semantic focus/window raise, never right-click), ContextMenu, Increment, Decrement. Mouse fallbacks are blocked under Screen Curtain or occlusion.",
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
            "description": "Execute a rapid deterministic sequence of actions (press_key, hold_key, mouse_relative, click, scroll, type, wait; max 200 steps, max 60000ms total, cancellable, foreground & UIPI verified) inside a single native call, reporting stepsExecuted and failedStepIndex on partial failure.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "window_id": { "type": "integer" },
                "scancode": { "type": "boolean", "default": true, "description": "Default scancode mode for key steps in this sequence (default: true)." },
                "steps": {
                  "type": "array",
                  "description": "Ordered action steps (1-200 steps), e.g. [{type:'hold_key', key:'w', duration_ms:800}, {type:'press_key', key:'e'}, {type:'wait', ms:300}, {type:'mouse_relative', dx:240, dy:0}].",
                  "items": {
                    "type": "object",
                    "properties": {
                      "type": { "type": "string", "enum": ["press_key", "hold_key", "mouse_relative", "click", "scroll", "type", "wait"] },
                      "key": { "type": "string", "description": "Key or chord for press_key / hold_key." },
                      "keys": { "type": "string", "description": "Alias for key in press_key / hold_key." },
                      "repeat": { "type": "integer", "description": "Repeat count (1-30) for press_key." },
                      "interval_ms": { "type": "integer", "description": "Delay between repeats (ms) for press_key." },
                      "duration_ms": { "type": "integer", "description": "Hold or move duration (ms) for hold_key / mouse_relative." },
                      "hold_ms": { "type": "integer", "description": "Key hold duration (ms) for press_key / hold_key." },
                      "scancode": { "type": "boolean", "description": "Per-step hardware scan code override for press_key / hold_key." },
                      "allow_screen_reader_keys": { "type": "boolean", "description": "Opt-in for blocked screen-reader chords in press_key / hold_key." },
                      "x": { "type": "number", "description": "X coordinate for click / scroll." },
                      "y": { "type": "number", "description": "Y coordinate for click / scroll." },
                      "element_index": { "type": "integer", "description": "UIA element index for click." },
                      "screenshot_id": { "type": "string", "description": "Screenshot ID for click / scroll." },
                      "dx": { "type": "integer", "description": "Relative X delta for mouse_relative." },
                      "dy": { "type": "integer", "description": "Relative Y delta for mouse_relative." },
                      "steps": { "type": "integer", "description": "Interpolation steps for mouse_relative." },
                      "button": { "type": "string", "enum": ["left", "right", "middle"], "description": "Mouse button for click." },
                      "click_count": { "type": "integer", "description": "Click count (1-3) for click." },
                      "clicks": { "type": "integer", "description": "Alias for click_count in click, or wheel notch count in scroll." },
                      "modifiers": { "type": "array", "items": { "type": "string" }, "description": "Modifier keys for click." },
                      "text": { "type": "string", "description": "Text to type for type step." },
                      "method": { "type": "string", "enum": ["auto", "unicode", "clipboard"], "description": "Typing method for type step." },
                      "clear_first": { "type": "boolean", "description": "Select-all and clear before typing in type step." },
                      "press_enter": { "type": "boolean", "description": "Press Enter after typing in type step." },
                      "sensitive": { "type": "boolean", "description": "Forbid clipboard for sensitive text in type step." },
                      "ms": { "type": "integer", "description": "Wait duration in ms (0-10000) for wait step." },
                      "direction": { "type": "string", "enum": ["up", "down", "left", "right"], "description": "Scroll direction for scroll step." },
                      "scroll_x": { "type": "integer", "description": "Horizontal wheel delta for scroll step." },
                      "scroll_y": { "type": "integer", "description": "Vertical wheel delta for scroll step." }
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
            "name": "computer_release_all_inputs",
            "description": "Emergency recovery tool: immediately releases all currently held keyboard keys and mouse buttons tracked by ComputerUseServer (and optionally standard Left/Right Ctrl, Shift, Alt modifiers) to unstick inputs after interrupted automation.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "release_common_modifiers": { "type": "boolean", "default": false, "description": "Also emit key-up for standard Left/Right Ctrl, Shift, Alt modifiers in addition to tracked held inputs (default: false)." }
              }
            }
          },
          {
            "name": "computer_js",
            "description": "Execute JavaScript in a permission-isolated persistent Node.js REPL session (--permission/--experimental-permission, --disallow-code-generation-from-strings, primitive-only VM boundary, Win32 Job Object lifecycle) with globalThis.sky bound to this native Windows engine plus write(), emitImage() (restricted to registered screenshot_ids / process temp dir, <=6 images, <=10MB each), and sleep(). State stored on globalThis persists across calls.",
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
            "description": "Capture the full desktop or a specific monitor (multi-monitor aware). Returns inline MCP image + screenshot.id + saved path + monitors + screenCurtain + warning. Validates output_path (local allowed dirs only, no UNC/traversal/symlinks, extension matches format). Prefer computer_get_window_state or computer_inspect_region when targeting a specific window (especially under Screen Curtain).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "monitor_index": { "type": "integer", "description": "Monitor index: omit for primary monitor, 0..N-1 for a specific monitor from monitors[], or -1 for all monitors (virtual desktop)." },
                "grid": { "type": "boolean", "default": false },
                "cursor": { "type": "boolean", "default": true },
                "max_width": { "type": "integer", "default": 1600 },
                "output_path": { "type": "string", "description": "Optional local .png/.jpg/.jpeg path inside an allowed user directory (must match format when both are given)." },
                "format": { "type": "string", "enum": ["png", "jpeg"], "description": "Image encoding format ('png' or 'jpeg'). When omitted with output_path, inferred from extension; defaults to 'png' otherwise." },
                "quality": { "type": "integer", "default": 85, "description": "JPEG quality (30-100, default: 85) when format is 'jpeg'." }
              }
            }
          },
          {
            "name": "computer_wait",
            "description": "Wait for a short duration (ms) OR poll until a window matching wait_for_window_title appears. Supports immediate cancellation via MCP notifications/cancelled.",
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
            await HandleMessageLineAsync(line, tools).ConfigureAwait(false);
        }

        // Stdin EOF: cancel ALL active inflight requests FIRST so no desktop input runs after client disconnect!
        foreach (var kv in _activeRequests)
        {
            try { kv.Value.Cancel(); } catch { }
        }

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
                // Notification: never emit a response.
                return;
            }
            else if (method == "notifications/cancelled")
            {
                if (paramsObj != null && paramsObj.TryGetPropertyValue("requestId", out var reqIdNode) && reqIdNode != null)
                {
                    string? reqKey = NormalizeRequestIdKey(reqIdNode);
                    if (reqKey != null && _activeRequests.TryGetValue(reqKey, out var cts))
                    {
                        try { cts.Cancel(); } catch { }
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

                if (!KnownToolNames.Contains(toolName))
                {
                    if (hasId)
                        await WriteErrorResponseAsync(id, -32602, $"Unknown tool: {toolName}").ConfigureAwait(false);
                    return;
                }

                string reqKey = hasId ? (NormalizeRequestIdKey(id) ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N");
                var cts = new CancellationTokenSource();
                _activeRequests[reqKey] = cts;

                var task = Task.Run(async () =>
                {
                    bool lockHeld = false;
                    try
                    {
                        await _toolLock.WaitAsync(cts.Token).ConfigureAwait(false);
                        lockHeld = true;

                        var (content, isError) = await DispatchToolAsync(toolName, toolArgs, cts.Token).ConfigureAwait(false);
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
                    }
                    catch (SequenceExecutionException seqEx)
                    {
                        if (hasId)
                        {
                            var errText = JsonSerializer.Serialize(new
                            {
                                status = "error",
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
                    }
                    finally
                    {
                        if (lockHeld) _toolLock.Release();
                        // Compare CTS instance before removing so duplicate requestIds never delete a newer active CTS!
                        _activeRequests.TryRemove(new KeyValuePair<string, CancellationTokenSource>(reqKey, cts));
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
                AddText(content, new
                {
                    status = launched ? "ok" : "error",
                    launched,
                    launchMethod = method,
                    windows = wins
                });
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
                bool incOcr = GetBool(args, "include_ocr", false);
                string? ocrLang = GetString(args, "ocr_lang");
                bool annotate = GetBool(args, "annotate", false);
                bool incPopups = GetBool(args, "include_popups", true);
                bool preferWgc = GetBool(args, "prefer_wgc", true);
                int maxEl = GetInt(args, "max_elements", 300);
                int maxW = GetInt(args, "max_width", 1440);
                string? format = GetString(args, "format");
                int quality = GetInt(args, "quality", 85);

                var state = await _svc.GetWindowStateAsync(
                    winId, incShot, incText, incOcr, annotate, maxEl, maxW,
                    includePopups: incPopups, preferWgc: preferWgc, format: format, quality: quality,
                    ct: ct, ocrLanguage: ocrLang).ConfigureAwait(false);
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
                    restoreFocus: restoreFocus).ConfigureAwait(false);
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
                bool sensitive = GetBool(args, "sensitive", false);
                bool restoreFocus = GetBool(args, "restore_focus", false);
                string refresh = GetString(args, "refresh") ?? "none";
                int settleMs = GetInt(args, "settle_ms", 180);

                var res = await _svc.SetValueAsync(
                    winId, elIdx, val, refresh, settleMs, ct,
                    sensitive: sensitive, restoreFocus: restoreFocus).ConfigureAwait(false);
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

            case "computer_release_all_inputs":
            {
                bool releaseCommonModifiers = GetBool(args, "release_common_modifiers", false);
                var (keysReleased, mouseReleased) = _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers);
                AddText(content, new
                {
                    status = "ok",
                    keysReleased,
                    mouseButtonsReleased = mouseReleased,
                    releasedCommonModifiers = releaseCommonModifiers
                });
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

                if (!evalRes.Ok)
                {
                    isError = true;
                    AddText(content, new
                    {
                        status = "error",
                        output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                        message = evalRes.Error ?? "JS execution failed",
                        emittedImages = 0
                    });
                }
                else
                {
                    AddText(content, new
                    {
                        status = "ok",
                        output = string.IsNullOrEmpty(evalRes.Output) ? null : evalRes.Output,
                        value = evalRes.Value,
                        emittedImages = imageBlocks.Count,
                        warnings = imageWarnings.Count > 0 ? imageWarnings : null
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
                int maxW = GetInt(args, "max_width", 1600);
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
                int ms = GetInt(args, "ms", 500);
                string? title = GetString(args, "wait_for_window_title");
                int timeoutMs = GetInt(args, "timeout_ms", 5000);
                var res = await _svc.WaitForAsync(ms, title, timeoutMs, ct).ConfigureAwait(false);
                AddText(content, res);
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

    public void Dispose()
    {
        foreach (var kv in _activeRequests)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        try { _svc.Input.ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
        _repl.Dispose();
        _toolLock.Dispose();
        _writeLock.Dispose();
    }
}
