---
name: computer-use
description: Native Windows Desktop GUI, visual assistance, and game automation skill (Window2 v3 architecture). Use when the user asks you to see or describe their screen (screen-reader/TTS-friendly), read inaccessible popups/notifications/images/game HUDs/minimaps/dialogues via zoomed Korean/English OCR, control native Windows apps privately via UIA v3 or WGC (including under Sense Reader / NVDA Screen Curtain), operate games with scan-code key holds / 3D relative camera look / action sequences, run batched JS automation in the hardened persistent computer_js REPL, or combine desktop tasks with ego lite / Playwright CDP web automation.
---

# Computer Use v3 (Windows Window2 + WGC + Game Assist + JS REPL)

Automate and visually assist across native Windows apps and games via the `computer-use-desktop` MCP server (`bin/ComputerUseServer.exe`, **22 MCP tools**), paired with **`ego-browser`** (`ego lite`) and Playwright CDP (`scripts/cdp_helper.py`) for web tasks.

> **Important:** Always call desktop tools through the `computer-use-desktop` MCP server (exposed as `computer-use-desktop` or namespaced such as `computer-use_computer-use-desktop` depending on Antigravity configuration; never invoke `ComputerUseServer.exe` via `run_command`, which executes on an isolated Windows desktop).

## Bundled Reference Docs
- `../../docs/guidance.md` — Workflow guide for **blind/screen-reader-friendly visual descriptions**, **Sense Reader & NVDA Screen Curtain privacy**, **Korean IME & OCR**, native apps, **game assistance**, hardened **`computer_js` REPL**, recovery (`computer_release_all_inputs`, `UIPI_ELEVATED_TARGET`), and **`ego-browser` / Playwright CDP** web routing.
- `../../docs/api.md` — Complete schema and return-shape reference for all **22 MCP tools**, `computer_js` (`sky.*`) helpers, validated zoom presets, image `format`/`quality`, `sensitive`, `restore_focus`, `include_system_overlays`, and key-guard conventions.
- `../../scripts/cdp_helper.py` — Playwright CDP helper for special Chrome/Edge sessions (certificates / local security modules), supporting `frames`, `--frame <idx|substr>`, `--all-frames`, `--timeout <ms>`, UTF-8 stdio, loopback endpoint validation, and password/OTP redaction across main frame & iframes.

## Quick Routing
1. **Web pages & visual web tasks:**
   - Default to the **`ego-browser`** skill (`ego lite`, logged-in Chrome profile + isolated Task Spaces; runs cleanly even under Screen Curtain without hijacking user focus/mouse).
   - For regular Chrome/Edge sites requiring certificates or local security modules, run `python %USERPROFILE%\.gemini\config\plugins\computer-use\scripts\cdp_helper.py` (or `scripts/cdp_helper.py` from the plugin root) via `run_command`. Prefer attaching to an already-open Chrome/Edge debugging port (`127.0.0.1:9222`) launched on the user's interactive desktop rather than calling `launch` from an isolated shell. Use `frames` to inspect iframes, `--frame <idx|substr>` or `--all-frames` on `snapshot`/`eval`/`click`/`fill` (`--frame` takes precedence), and `--timeout <ms>` as needed.
2. **Native Windows apps (accessible UI & Screen Curtain safe):**
   - Discover with `computer_list_apps` / `computer_list_windows` (pass `include_system_overlays: true` for Windows Toast notifications, Quick Settings, tray popups, or untitled alert modals).
   - Observe non-intrusively with `computer_get_window_state` (WGC/`PrintWindow` occluded-safe; returns `screenshots[].id`, password-redacted `[password]` UIA tree, `imeState`, `ocrLanguage`, `screenCurtain`, and `warnings`).
   - Act UIA-first: `computer_click({ window_id, element_index })` (requires `window_id`; simple left-click tries pure UIA `Invoke`/`Toggle`/`Select`/`Expand` first without stealing focus), `computer_set_value`, semantic `computer_secondary_action`, or `computer_type` (pass `sensitive: true` for passwords/PINs/tokens so the clipboard is never touched; pass `restore_focus: true` to return the user's prior focus). Check `postActionSummary` for focus changes or newly opened dialogs.
   - **Screen Curtain privacy:** Never disable or flash Sense Reader (`xvsrd.exe`, `Ctrl+Alt+\`) or NVDA (`NVDA+Ctrl+Esc`) Screen Curtain. `Ctrl+Alt+\`, `Insert+*`, and `CapsLock+*` chords are blocked in code unless `allow_screen_reader_keys: true` is passed after explicit user permission. Never rely on mouse fallbacks under Sense Reader Screen Curtain; use UIA semantic actions or `Focus` + keyboard navigation instead.
   - **Recovery:** Call `computer_release_all_inputs` (`release_common_modifiers: true` if needed) to clear any stuck key or mouse button. Elevated windows (`isElevated: true`) reject non-admin `SendInput` with `UIPI_ELEVATED_TARGET`.
3. **Games & non-UIA visual UIs (single-player / offline / non-anti-cheat):**
   - Observe with `computer_get_window_state({ window_id, include_text: false, prefer_wgc: true })` (optionally `format: "jpeg", quality: 85`) + `computer_inspect_region({ window_id, region: "dialog_bottom" | "subtitle" | "hud_top" | "minimap_tr" | ..., zoom: 2.0, include_ocr: true, ocr_lang: "ko" })`. Check `imeState` before sending letter keys (`WASD`).
   - Control with `computer_press_key({ scancode: true, hold_ms: 65 })`, `computer_hold_key`, `computer_mouse_relative`, and `computer_sequence` (`press_key`, `hold_key`, `mouse_relative`, `click`, `scroll`, `type`, `wait`).
4. **Multi-step loops & conditional flows:**
   - Use `computer_js` (permission-isolated persistent Node.js REPL with `sky`, `write`, `emitImage`, `sleep`; `fetch` disabled unless `COMPUTER_JS_ALLOW_FETCH=1`) and `computer_js_reset` to batch discovery, OCR polling, branching, and retries in one turn.

## Screen-Reader / TTS Reporting Style
When describing screens, menus, notifications, popups, charts, or game states to the user:
- Start with a **1–2 sentence core summary** of what is happening right now.
- Follow with concise, spoken-friendly bullets for **key choices, buttons, values, or dialogue text**.
- Skip raw pixel coordinates, verbose markdown tables, and decorative icon lists unless explicitly requested.
