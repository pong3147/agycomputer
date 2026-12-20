# Antigravity Computer Use v3 (Windows Window2 Architecture)

Windows desktop GUI automation, screen-reader-friendly visual assistance, and game assistance plugin for **Google Antigravity** (and any stdio MCP client supporting protocol versions `2024-11-05`, `2025-03-26`, or `2025-06-18`).

Built around the **Window2** architecture (`Windows.Graphics.Capture` + Windows UI Automation v3 + Win32 `SendInput` + hardened persistent Node.js JS REPL), with built-in routing for **ego lite (`ego-browser`)** and **Playwright CDP** (`scripts/cdp_helper.py`) on web tasks.

---

## Key Features / 주요 기능

- **3-Tier Occluded-Safe Window Capture (Persistent WGC Session + GPU Readback -> `PrintWindow` -> Occlusion-Gated Screen Fallback)**
  - Uses native **`Windows.Graphics.Capture` (WGC)** with **persistent per-window capture session reuse**, **D3D11 staging-texture GPU partial-region & 1x1 pixel readback**, `IsBorderRequired = false` (Windows 11 build `20348`+), and `IsCursorCaptureEnabled = false` to capture DirectX/Vulkan/OpenGL games, Electron, Chrome, WinUI 3, UWP, and Win32 windows **even when occluded**, without stealing focus or moving the cursor.
  - Supports **SIMD diff-crop waiting (`computer_wait` with `after_screenshot_id` / `sky.wait_for_change`)** that returns only the minimal changed rectangle instead of full-window screenshots, plus zero-token GPU pixel sampling (`sky.read_pixels` / `sky.wait_for_pixels`) for non-UIA controls and game HUDs.
  - Guards Tier-3 `CopyFromScreen` against full occlusion and never falls back to `CopyFromScreen` under Screen Curtain.
  - Captures owned transient popups/menus/dialogs (`include_popups`, sorted by `zIndex`), defaults to token-efficient **JPEG (`format: "jpeg"`, `quality: 85`, `max_width: 1280`)** with lossless PNG opt-in (`format: "png"`), inline MCP `image/jpeg` / `image/png` blocks (magic-byte validated, up to 10 MB per image and 6 images per response), and DPI/scale-aware `screenshots[].id` coordinate mapping. OCR always runs on clean pre-annotation lossless pixels.
- **Sense Reader & NVDA Screen Curtain Support (Strict Privacy)**
  - Detects **Sense Reader (`xvsrd.exe`, `Ctrl+Alt+\` toggle, `Insert+A` status)** via its topmost privacy window and **NVDA (`nvda.exe`, `NVDA+Ctrl+Esc`)** non-intrusively via persisted `nvda.ini` settings (without invoking Windows Magnification API from an external process so NVDA's curtain never flashes or conflicts; note that a one-shot temporary `NVDA+Ctrl+Esc` session curtain not saved to `nvda.ini` is not statically detectable), reporting `screenCurtain` metadata across discovery and capture tools.
  - **Never disables or flashes the user's Screen Curtain.** Uses occluded-safe WGC/`PrintWindow` per-window capture and **UIA-first semantic interaction** (`computer_click` with `element_index`, `computer_set_value`, semantic `computer_secondary_action`) while blocking physical mouse clicks and mouse fallbacks under a blocking Screen Curtain.
- **Windows UI Automation v3 (`CUIAutomation8` + Bounded `ControlViewWalker`)**
  - Fast, bounded, indexed accessibility tree (`[0]`, `[1]`, `[2]`..., default `max_elements: 150`, `include_bounds: false` to keep token footprint compact) with live `RuntimeId` + 60-second TTL stale-element validation (no silent stale-coordinate fallback), HWND-isolated focus (`focusedElement`, `selectedElements`, `selectedText`, `documentText`), and rich accessibility properties (`RangeValue`, `HelpText`, `LiveSetting`, `IsOffscreen`, `IsDialog`, heading levels, alt text).
  - Supports UIA-first `computer_click` (`element_index` or live `target: { name, role, automationId }` selector), clipboard-free `computer_set_value` (`ValuePattern`), native UIA patterns (`computer_secondary_action`: `Invoke`, `Expand`, `Collapse`, `Toggle`, `Select`, `AddToSelection`, `RemoveFromSelection`, `Scroll Up/Down/Left/Right`, `ScrollIntoView`, `Focus`, semantic `Raise`, `Increment`, `Decrement`), native condition waiting (`computer_wait` / `sky.wait_for` for `visible`, `enabled`, `gone`), optional **`restore_focus`** to return focus to the user's previous window, and **`include_system_overlays`** on `computer_list_windows` to inspect Windows Toast notifications, Quick Settings, system tray, and untitled alert modals.
- **Zoomed Region Inspection + Korean-Prioritized Built-in Windows OCR (`computer_inspect_region`)**
  - Crops any validated named preset (`dialog_bottom`, `subtitle`, `hud_top`, `minimap_tr`, `minimap_br`, `minimap_tl`, `minimap_bl`, `center`, etc.) or custom/normalized box at full physical resolution with aspect-preserving zoom (up to `2200px`).
  - Runs built-in **`Windows.Media.Ocr`** on clean **pre-annotation lossless pixels** (zero external model downloads), prioritizing Korean (`ko-KR` / `ko`) when installed or any explicit BCP-47 `ocr_lang`, and maps clicks directly via `screenshot.id`.
- **Password & Privacy Protections**
  - **UIA `IsPassword` redaction:** detects password controls, masks `ValuePattern`/`TextPattern`/`selectedText`/`documentText`, and tags them `[password]` in the tree.
  - **`cdp_helper.py` password/OTP redaction:** never reads `el.value` on `<input type="password">` or password/OTP `autocomplete` fields across the main frame and all child iframes (`isPassword: true`, `value: "[REDACTED]"`).
  - **`sensitive: true` clipboard-free typing:** available on `computer_type`, `computer_set_value`, and `computer_sequence` `type` steps to force direct Unicode `SendInput` / UIA `ValuePattern` and strictly forbid clipboard usage.
  - **Windows `Win+V` & Cloud Clipboard history suppression:** clipboard-preserving paste uses an `HWND_MESSAGE` owner window, attaches `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory`, and `CanUploadToCloudClipboard` (`DWORD 0`) on both write and restore, and skips clobbering rich/OLE/oversized (>16 MB) clipboards in `auto` mode.
- **Game-Ready `SendInput` Engine, Screen-Reader Key Guard & Recovery**
  - Hardware scan-code mode (`KEYEVENTF_SCANCODE`) for DirectInput / Raw Input / Unity / Unreal / Steam games, with proper extended Korean `hangul`/`hanja` scan codes and target-window `imeState` reporting.
  - Continuous key/chord holds (`computer_hold_key`), smooth 3D relative camera look (`computer_mouse_relative`), bounded multi-step combos (`computer_sequence`), UIPI elevated-window detection (`isElevated` / `UIPI_ELEVATED_TARGET`), verified foreground checks, **scoped physical emergency stop key hook (`Esc` by default while active, ignoring injected `SendInput` keys; `COMPUTER_USE_EMERGENCY_STOP_KEY=esc|pause|scrolllock|off`)**, structured error codes with side-effect `outcome` (`"none" | "unknown"`), and **`computer_release_all_inputs`** emergency stuck-input recovery (plus automatic release on cancellation/exit).
  - **Screen-reader key guard:** blocks `Ctrl+Alt+\` (Sense Reader Screen Curtain toggle) and `Insert+*` / `CapsLock+*` chords unless `allow_screen_reader_keys: true` is explicitly passed, while allowing the standard 2-key copy/paste chords `Ctrl+Insert` and `Shift+Insert`.
- **Hardened Persistent Node.js JS REPL (`computer_js` / `computer_js_reset`)**
  - Defense-in-depth guardrail isolation: resolves `node.exe` strictly from absolute `PATH` entries (or an explicit `COMPUTER_JS_NODE` path, ignoring CWD) and launches Node.js with `--permission` (Node 22.13+/23.5+/24+) or `--experimental-permission` (Node 20.0–22.12/23.0–23.4), read-only FS scoped strictly to `repl/`, `--disallow-code-generation-from-strings`, `--experimental-vm-modules` with a VM-realm `importModuleDynamically` blocker (preventing dynamic `import()` realm leaks), randomized nonce-labeled cell wrapping, strict primitive-only VM realm isolation (`codeGeneration: { strings: false, wasm: false }`), and a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) for leak-free lifecycle cleanup. Because `sky.*` has desktop GUI control, this sandbox specifically prevents JS code from directly writing files, spawning child processes, or making unconfigured network calls.
  - `sky.*` capture helpers default to `emit: false` (opt in with `emit: true` or `emitImage()`) so multi-step loops never flood the context with intermediate screenshots; `emitImage()` containment allows only registered `screenshot_id`s or local PNG/JPEG files strictly inside the server's per-process temp capture directory (no UNC/device/ADS/symlinks, <= 10 MB each, <= 6 per response; OneDrive cloud placeholder reparse tags are supported consistently with `output_path`). Output and return values are capped at 16,000 and 12,000 chars with head/tail preservation and truncation warnings.
  - `fetch` is **disabled by default** and enabled only when `COMPUTER_JS_ALLOW_FETCH=1` is explicitly configured in the server environment (`http:`/`https:` only, streaming 10 MB cap, redirect hop validation, and loopback/private/metadata IP blocking unless `COMPUTER_JS_ALLOW_PRIVATE_FETCH=1` is also set). Runtime-level network blocking (`--allow-net`) applies on Node 25+; on Node 20–24, `fetch` restriction relies on VM context omission and dynamic `import()` blocking rather than an OS/runtime network permission boundary.
- **Screen-Reader-Friendly Visual Assistance & Web Routing**
  - Designed for blind/low-vision users (NVDA / Sense Reader / JAWS): concise 1–2 sentence core summaries + actionable options first, non-intrusive read-only observation, and practical safety guardrails.
  - Pairs naturally with **ego lite (`ego-browser`)** for logged-in web tasks and includes `scripts/cdp_helper.py` (Playwright CDP) with **iframe support (`frames`, `--frame`, `--all-frames`)**, `--timeout`, UTF-8 stdio handling, loopback endpoint protection, and browser-specific isolated profiles for certificate/security-module Chrome/Edge sites.

---

## Requirements

- **OS:** Windows 10 2004+ (build `19041`+) or Windows 11 — **x64 and ARM64** compatible (`SupportedOSPlatformVersion` `10.0.19041.0`; Windows 11 build `20348`+ recommended for borderless WGC `IsBorderRequired = false`).
- **Build:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`net10.0-windows10.0.22621.0`).
- **Windows OCR Language Pack (Recommended):** Install the Korean (`ko-KR`) and/or English Windows OCR language pack under **Windows Settings -> Time & language -> Language & region -> Language options**. `ComputerUseServer.exe self-test` checks `ocrAvailable`, `koreanOcrAvailable`, and `availableOcrLanguages` automatically.
- **Optional:**
  - **Node.js 20+** — required only for `computer_js` / `computer_js_reset` persistent JS REPL (Node 22.13+/24+ uses `--permission`; Node 20.0–22.12 uses `--experimental-permission`; Node 25+ adds runtime `--allow-net`; set `COMPUTER_JS_NODE` to pin a specific `node.exe` path).
  - **Python 3.10+ & `playwright`** — required only for `scripts/cdp_helper.py` (or the legacy `server.py` compatibility shim).
  - **ego lite (`ego-browser`)** — recommended companion browser for logged-in web tasks.

---

## Quick Install (Antigravity Plugin)

Run with `-ExecutionPolicy Bypass` so installation works under Windows' default `Restricted` PowerShell execution policy:

```powershell
git clone https://github.com/pong3147/agycomputer.git
cd agycomputer
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Optional installer flags:

- `-TargetDir <path>` — install to a custom plugin directory (defaults to `%USERPROFILE%\.gemini\config\plugins\computer-use`; refuses in-place, subdirectory, parent, or drive-root destinations).
- `-StopRunning` — stop any running `ComputerUseServer.exe` or legacy `server.py` processes belonging to `TargetDir` before swapping binaries.

Example upgrade stopping an active instance:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -StopRunning
```

`install.ps1` verifies `.NET 10 SDK` and `Node.js 20+`, builds `src/ComputerUseServer.csproj` (Release) in an isolated temporary staging directory, atomically swaps `bin/` (moving locked binaries to `.bin_old_*` or rolling back cleanly on hard locks), copies bundle folders cleanly without nesting, backs up (`mcp_config.json.bak`) and merges `mcp_config.json` while preserving custom `env` entries, and runs `ComputerUseServer.exe self-test` (WGC, UIA3, Windows/Korean OCR, and Node REPL probes).

> **Important (Reloading After Install or Upgrade):** You must **fully restart Antigravity** (close all Antigravity windows and reopen it) so the language server reloads the updated `ComputerUseServer.exe` binary and exposes all **22 MCP tools**. Starting a new chat alone will **not** reload the MCP server binary.

### Standalone MCP Client Usage (Claude Desktop / Codex / Generic MCP)

Build the binary and register it in any stdio MCP client:

```powershell
dotnet build src/ComputerUseServer.csproj -c Release -o bin
```

```json
{
  "mcpServers": {
    "computer-use-desktop": {
      "command": "C:/path/to/agycomputer/bin/ComputerUseServer.exe",
      "args": ["--mcp"]
    }
  }
}
```

---

## Included MCP Tools (22)

- **Discovery & Lifecycle (5):** `computer_list_apps`, `computer_launch_app`, `computer_list_windows`, `computer_get_window`, `computer_activate_window`
- **Observation & OCR (4):** `computer_get_window_state`, `computer_inspect_region`, `computer_screenshot`, `computer_wait`
- **Native UI, Game Input & Recovery (11):** `computer_click`, `computer_set_value`, `computer_type`, `computer_press_key`, `computer_hold_key`, `computer_mouse_relative`, `computer_scroll`, `computer_drag`, `computer_secondary_action`, `computer_sequence`, `computer_release_all_inputs`
- **Persistent JS REPL (2):** `computer_js`, `computer_js_reset`

See [docs/api.md](docs/api.md) and [docs/guidance.md](docs/guidance.md) for complete parameter schemas, return shapes, and workflow guidance.

---

## Diagnostics & Running Tests

Run the built-in diagnostic check (verifies WGC, UIA3, Windows/Korean OCR language packs, and Node.js permission-mode REPL):

```powershell
.\bin\ComputerUseServer.exe self-test
```

Run the full automated test suites (.NET xUnit + Python `unittest`):

```powershell
dotnet test
python -m unittest tests/test_cdp_helper.py
```

---

## Repository Layout

```text
├── src/                      # .NET 10 C# native MCP server (WGC, UIA3, SendInput, OCR, JS REPL host)
├── repl/worker.mjs           # Permission-isolated Node.js VM worker exposing globalThis.sky & emitImage()
├── scripts/cdp_helper.py     # Optional Playwright CDP helper for Chrome/Edge (with iframe & privacy support)
├── skills/computer-use/      # Native Windows desktop, visual assistance & game skill (SKILL.md)
├── skills/cdp-browser/       # Separate Playwright CDP skill for certificate/security-module Chrome/Edge (SKILL.md)
├── docs/                     # Tool API reference (api.md) and operational guidance (guidance.md)
├── rules/AGENTS.md           # Compact always-on routing, token-efficiency, screen-reader & safety rules
├── tests/                    # Automated tests (ComputerUseServer.Tests xUnit suite & test_cdp_helper.py)
├── assets/logo.svg           # Plugin icon
├── plugin.json               # Antigravity plugin manifest
├── mcp_config.example.json   # Portable MCP server config template
├── server.py                 # Legacy Python compatibility shim (Win32 Job Object lifecycle)
├── install.ps1               # Windows builder, atomic upgrader & Antigravity plugin installer
├── ComputerUseServer.sln     # Root .NET solution enabling 'dotnet test' from repository root
└── LICENSE                   # MIT License
```

## License

MIT — see [LICENSE](LICENSE).
