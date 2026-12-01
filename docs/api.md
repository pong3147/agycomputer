# Computer Use v3 API Reference (21 MCP Tools + Persistent `computer_js`)

Server name: `computer-use-desktop` (exposed as `computer-use-desktop` or namespaced such as `computer-use_computer-use-desktop` depending on Antigravity configuration).

## 1. App & Window Discovery / Lifecycle (Non-Intrusive)
| Tool | Purpose | Key Parameters |
| :--- | :--- | :--- |
| `computer_list_apps` | List installed Start Menu/Store apps (`AppsFolder`) and running apps with open `windows[]`. | `query?`, `include_installed?` (`true`) |
| `computer_launch_app` | Launch by canonical `app` id (AUMID) or `.exe` path and wait for its window. | `app`, `arguments?`, `wait_ms?` (`3000`) |
| `computer_list_windows` | List visible, non-cloaked targetable desktop windows (and `screenCurtain` if Sense Reader Screen Curtain is active). | `query?`, `pid?`, `include_minimized?` (`true`) |
| `computer_get_window` | Rehydrate/validate an open window by `window_id`. | `window_id` |
| `computer_activate_window` | Restore if minimized and bring window to foreground. | `window_id` |

## 2. Visual & Accessibility Observation (Zero Focus/Cursor/Clipboard Interference)
| Tool | Purpose | Key Parameters |
| :--- | :--- | :--- |
| `computer_get_window_state` | Capture window via **3-tier occluded-safe pipeline (`WGC` → `PrintWindow` → screen fallback)** + owned popups (`zIndex`), returning inline MCP image + `screenshotId` + UIA v3 indexed accessibility tree (`[0..N]`, `focusedElement`, `selectedElements`, `selectedText`, `documentText`), optional Set-of-Marks & Korean/English OCR. | `window_id?`, `include_screenshot?` (`true`), `include_text?` (`true`), `include_ocr?` (`false`), `annotate?` (`false`), `prefer_wgc?` (`true`), `max_elements?` (`300`), `max_width?` (`1440`), `format?` (`"png"\|"jpeg"`, default `"png"`), `quality?` (`30..100`, default `85`) |
| `computer_inspect_region` | Crop a region at **full native resolution** (WGC/PrintWindow), upscale by `zoom` (default `2.0x`), run Korean/English `Windows.Media.Ocr`, and return sharp inline image + clickable `screenshot_id`. OCR always runs on lossless frames before any JPEG encoding. | `window_id?`, `region?` (`top_left`, `top_right`, `bottom_left`, `bottom_right`, `top`, `hud_top`, `bottom`, `dialog_bottom`, `left`, `right`, `center`, `minimap_tr`, `minimap_br`, `minimap_tl`, `minimap_bl`, `full`), or custom `x, y, width, height` (px or normalized `0..1`), `zoom?` (`2.0`), `include_ocr?` (`true`), `prefer_wgc?` (`true`), `format?` (`"png"\|"jpeg"`, default `"png"`), `quality?` (`30..100`, default `85`) |
| `computer_screenshot` | Capture primary monitor, specific monitor (`0..N`), or full multi-monitor virtual desktop (`-1`). | `monitor_index?`, `grid?` (`false`), `cursor?` (`true`), `max_width?` (`1600`), `output_path?`, `format?` (`"png"\|"jpeg"`, default `"png"`), `quality?` (`30..100`, default `85`) |
| `computer_wait` | Sleep (`ms`) or poll until a window matching `wait_for_window_title` opens (cancellable via `notifications/cancelled`). | `ms?` (`500`), `wait_for_window_title?`, `timeout_ms?` (`5000`) |

## 3. Native UI & Game Input Actions
All mutating tools below accept optional `refresh` (`"none" | "text" | "screenshot" | "both"`) and `settle_ms` (default `180`). `SendInput` failures (such as Windows UIPI blocking on elevated/UAC windows) raise an explicit error rather than silently succeeding.

| Tool | Purpose | Key Parameters |
| :--- | :--- | :--- |
| `computer_click` | Click UIA `element_index` OR coordinates `(x, y)` mapped via `screenshot_id` (works with both full-window and zoomed region captures!). Skips click-through overlays (`WS_EX_TRANSPARENT`/alpha=0); under Sense Reader Screen Curtain, `element_index` automatically falls back to UIA semantic activation (`Invoke`/`Toggle`/`Select`/`Expand`). | `window_id?`, `element_index?` OR (`x`, `y`, `screenshot_id?`), `button?`, `click_count?`, `modifiers?` |
| `computer_set_value` | Set editable UIA element text via `ValuePattern` (clipboard-free, Unicode/Korean-safe) with click+clear+type fallback. | `window_id`, `element_index`, `value` |
| `computer_type` | Type literal text via `SendInput KEYEVENTF_UNICODE` (IME-independent, clipboard-free up to 250 chars; full HGLOBAL multi-format clipboard-preserving paste for large blocks). | `window_id?`, `text`, `method?` (`auto\|unicode\|clipboard`), `clear_first?`, `press_enter?` |
| `computer_press_key` | Press key or `+`-chord (standard names, literal `+` e.g. `"ctrl++"`, and X11 keysyms). Set `scancode: true` for DirectInput/RawInput games (`hold_ms` defaults to `65ms` in scancode mode). | `window_id?`, `key`, `repeat?`, `hold_ms?`, `scancode?` (`false`), `interval_ms?` (`45`) |
| `computer_hold_key` | Continuously hold a key or chord (`'w'`, `'shift+w'`, `'left'`, `'space'`) using hardware scan codes (default `true`). | `window_id?`, `key`, `duration_ms` (`30..15000`), `scancode?` (`true`) |
| `computer_mouse_relative` | Smooth interpolated relative mouse movement (`MOUSEEVENTF_MOVE`) for 3D game camera turning (`+dx` right, `-dx` left, `+dy` down, `-dy` up). | `window_id?`, `dx`, `dy?` (`0`), `steps?` (`12`), `duration_ms?` (`180`) |
| `computer_scroll` | Vertical/horizontal scroll (`+scroll_y` down, `-scroll_y` up; `+scroll_x` right, `-scroll_x` left). | `window_id?`, `screenshot_id?`, `x`, `y`, `scroll_x?`, `scroll_y?` |
| `computer_drag` | Smooth interpolated drag from `(from_x, from_y)` to `(to_x, to_y)`. | `window_id?`, `screenshot_id?`, `from_x`, `from_y`, `to_x`, `to_y`, `button?`, `duration_ms?` |
| `computer_secondary_action` | Native UIA control patterns: `Invoke`, `Expand`, `Collapse`, `Toggle`, `Select`, `AddToSelection`, `RemoveFromSelection`, `Scroll Up/Down/Left/Right`, `ScrollIntoView`, `Focus`, `Raise`, `ContextMenu`, `Increment`, `Decrement`. | `window_id`, `element_index`, `action` |
| `computer_sequence` | Rapid deterministic action combo (`press_key`, `hold_key`, `mouse_relative`, `click`, `type`, `wait`) in one native call + optional final capture. | `window_id?`, `scancode?` (`true`), `steps[]`, `refresh?` (`screenshot`) |

## 4. Persistent Node.js JS REPL (ChatGPT `node_repl` Pattern)
| Tool | Purpose | Key Parameters |
| :--- | :--- | :--- |
| `computer_js` | Run async JavaScript (top-level `await`) in a hardened persistent Node.js VM context (string codegen/wasm disabled; `fetch` disabled unless `COMPUTER_JS_ALLOW_FETCH=1`). State on `globalThis` persists across calls. Pre-bound globals: `sky`, `write()`, `emitImage()`, `sleep()`, `nodeRepl`, `console`. | `code`, `timeout_ms?` (`30000`) |
| `computer_js_reset` | Reset the persistent Node.js worker (clears `globalThis` without affecting desktop apps). | `{}` |

### Pre-bound `sky` methods inside `computer_js`
`sky.list_apps(opts)`, `sky.launch_app(opts)`, `sky.list_windows(opts)`, `sky.get_window(id)`, `sky.activate_window(id)`, `sky.get_window_state(opts)` *(auto-emits screenshot unless `emit: false`)*, `sky.inspect_region(opts)` *(auto-emits zoomed crop)*, `sky.click(opts)`, `sky.set_value(opts)`, `sky.type_text(opts)`, `sky.press_key(opts)`, `sky.hold_key(opts)`, `sky.mouse_relative(opts)`, `sky.scroll(opts)`, `sky.drag(opts)`, `sky.secondary_action(opts)`, `sky.sequence(opts)`, `sky.screenshot(opts)`, `sky.wait(msOrOpts)`.

Accepts either `{ window_id: 123 }` or ChatGPT-style `{ window: targetWindow }` seamlessly.
