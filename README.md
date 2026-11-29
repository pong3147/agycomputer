# Antigravity Computer Use v3 (Windows Window2 Architecture)

Windows desktop GUI automation, visual assistance (screen-reader / TTS friendly), and game assistance plugin for **Google Antigravity** (and any MCP `2024-11-05` client).

Built around the **Window2** architecture (`Windows.Graphics.Capture` + Windows UI Automation v3 + Win32 `SendInput` + persistent Node.js JS REPL), with built-in routing for **ego lite (`ego-browser`)** and **Playwright CDP** on web tasks.

---

## Key Features / 주요 기능

- **3-Tier Occluded-Safe Window Capture (`WGC` → `PrintWindow` → Screen Fallback)**
  - Uses native **`Windows.Graphics.Capture` (WGC)** with `IsBorderRequired = false` (Windows 11+) and `IsCursorCaptureEnabled = false` to capture DirectX/Vulkan/OpenGL games, Electron, Chrome, WinUI 3, UWP, and Win32 windows **even when occluded**, without stealing focus or moving the cursor.
  - Captures owned transient popups/menus/dialogs sorted by `zIndex` and returns **inline MCP `image/png` blocks** alongside DPI/scale-aware `screenshot_id` coordinate mapping.
- **Windows UI Automation v3 (`CUIAutomation8` + `IUIAutomationCacheRequest`)**
  - Fast, pruned, indexed accessibility tree (`[0]`, `[1]`, `[2]`...) plus `focusedElement`, `selectedElements`, `selectedText`, and `documentText`.
  - Semantic control interaction via `computer_click` (`element_index`), clipboard-free `computer_set_value` (`ValuePattern`), and native UIA patterns (`computer_secondary_action`: `Expand`, `Collapse`, `Toggle`, `Select`, `Scroll`, `ScrollIntoView`, `Raise`, etc.).
- **Zoomed Region Inspection + Built-in Windows OCR (`computer_inspect_region`)**
  - Crops any named preset (`dialog_bottom`, `minimap_tr`, `minimap_br`, `hud_top`, `center`, etc.) or custom/normalized box at full physical resolution, upscales cleanly (`zoom`), runs native **`Windows.Media.Ocr`** (Korean/English & user profile languages, zero external model downloads), and maps clicks directly inside the zoomed region.
- **Game-Ready `SendInput` Engine**
  - **Hardware scan-code mode (`KEYEVENTF_SCANCODE`)** for DirectInput / Raw Input / Unity / Unreal / Steam games.
  - **Continuous key/chord holds (`computer_hold_key`)**, **smooth 3D relative camera look (`computer_mouse_relative`)**, and **millisecond-timed action combos (`computer_sequence`)**.
  - IME-independent, clipboard-safe Unicode/Korean typing (`KEYEVENTF_UNICODE`, with clipboard save/restore for long blocks) and X11 keysym + standard key chord support.
- **Persistent Node.js JS REPL (`computer_js` / `computer_js_reset`)**
  - Persistent `globalThis` VM worker pre-bound with `sky`, `write()`, `emitImage()`, and `sleep()` so agents can batch discovery, loops, retries, and conditional actions in a single turn.
- **Screen-Reader-Friendly Visual Assistance & Web Routing**
  - Designed for blind/low-vision users (NVDA / Sense Reader / JAWS): concise 1–2 sentence core summaries + actionable options first, non-intrusive read-only observation, and practical safety guardrails.
  - Pairs naturally with **ego lite (`ego-browser`)** for logged-in web tasks and includes `scripts/cdp_helper.py` (Playwright CDP) for Chrome/Edge certificate/security-module sites.

---

## Requirements

- **OS:** Windows 10 (19041+) / Windows 11 (x64; Windows 11 22H2+ recommended for borderless WGC)
- **Build:** [.NET 10 SDK](https://dotnet.microsoft.com/download) (`net10.0-windows10.0.22621.0`)
- **Optional:**
  - **Node.js 20+** — required for `computer_js` / `computer_js_reset` persistent JS REPL
  - **Python 3.10+ & `playwright`** — required only for `scripts/cdp_helper.py`
  - **ego lite (`ego-browser`)** — recommended companion browser for logged-in web tasks

---

## Quick Install (Antigravity Plugin)

```powershell
git clone https://github.com/pong3147/antigravity-computer-use.git
cd antigravity-computer-use
.\install.ps1
```

`install.ps1` compiles `src/ComputerUseServer.csproj` in Release mode, installs the plugin bundle into `%USERPROFILE%\.gemini\config\plugins\computer-use`, generates a local `mcp_config.json`, and runs `ComputerUseServer.exe self-test`. <!-- sanitize: allow Antigravity standard global plugin root -->

After installing, open Antigravity **Customizations** and toggle `computer-use` (or start a new chat) to activate all **21 MCP tools**.

### Standalone MCP Client Usage (Claude Desktop / Codex / Generic MCP)

Build the binary and register it in any stdio MCP client:

```powershell
dotnet build src/ComputerUseServer.csproj -c Release -o bin
```

```json
{
  "mcpServers": {
    "computer-use-desktop": {
      "command": "C:/path/to/antigravity-computer-use/bin/ComputerUseServer.exe",
      "args": ["--mcp"]
    }
  }
}
```

---

## Included MCP Tools (21)

- **Discovery & Lifecycle:** `computer_list_apps`, `computer_launch_app`, `computer_list_windows`, `computer_get_window`, `computer_activate_window`
- **Observation & OCR:** `computer_get_window_state`, `computer_inspect_region`, `computer_screenshot`, `computer_wait`
- **Native UI & Game Input:** `computer_click`, `computer_set_value`, `computer_type`, `computer_press_key`, `computer_hold_key`, `computer_mouse_relative`, `computer_scroll`, `computer_drag`, `computer_secondary_action`, `computer_sequence`
- **Persistent JS REPL:** `computer_js`, `computer_js_reset`

See [docs/api.md](docs/api.md) and [docs/guidance.md](docs/guidance.md) for complete schemas and usage patterns.

---

## Repository Layout

```text
├── src/                      # .NET 10 C# native MCP server (WGC, UIA3, SendInput, OCR, JS REPL host)
├── repl/worker.mjs           # Persistent Node.js VM worker exposing globalThis.sky & emitImage()
├── scripts/cdp_helper.py     # Optional Playwright CDP helper for Chrome/Edge
├── skills/computer-use/      # Antigravity agent skill (SKILL.md)
├── docs/                     # Tool API reference (api.md) and workflow guidance (guidance.md)
├── rules/AGENTS.md           # Always-on plugin precision, screen-reader UX, and safety rules
├── assets/logo.svg           # Plugin icon
├── plugin.json               # Antigravity plugin manifest
├── mcp_config.example.json   # Portable MCP server config template
├── install.ps1               # One-command Windows builder & Antigravity plugin installer
└── LICENSE                   # MIT License
```

## License

MIT — see [LICENSE](LICENSE).
