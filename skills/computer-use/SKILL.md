---
name: computer-use
description: Native Windows desktop GUI automation, screen-reader visual assistance, zoomed Korean/English OCR, game input (scan-code key holds, 3D relative mouse, action sequences), and persistent computer_js REPL via the computer-use-desktop MCP server. Do not use for general web browsing (use ego-browser) or certificate/security-module Chrome/Edge sites (use cdp-browser).
---

# Computer Use v3 (Windows Window2 + WGC + Game Assist + JS REPL)

Automate and visually assist across native Windows apps and games via the `computer-use-desktop` MCP server (`bin/ComputerUseServer.exe`, 22 MCP tools).

Always call desktop tools through the `computer-use-desktop` MCP server (exposed as `computer-use-desktop` or namespaced such as `computer-use_computer-use-desktop` depending on Antigravity configuration). Never invoke `ComputerUseServer.exe` via `run_command`, which runs on an isolated Windows desktop.

## Web Handoff

- General and logged-in web pages: use the `ego-browser` skill (`ego lite`).
- Chrome/Edge sites requiring local certificates or security modules: use the `cdp-browser` skill (`scripts/cdp_helper.py`).
- Do not pixel-automate web browsers through desktop MCP unless the UI is visually inaccessible or requires OS-level dialog interaction.

## Bundled Reference Docs

- `../../docs/guidance.md` — Operational guide for screen-reader visual descriptions, Sense Reader and NVDA Screen Curtain privacy, Korean IME and OCR, native apps, game assistance, and hardened `computer_js` REPL patterns.
- `../../docs/api.md` — Complete parameter schemas and return shapes for all 22 MCP tools, `sky.*` helpers, zoom presets, `include_bounds`, `format`/`quality`, `sensitive`, `restore_focus`, and `include_system_overlays`.

## Token and Batch Efficiency

- Accessible native apps: consider `computer_get_window_state({ window_id, include_screenshot: false })` first when the UIA tree alone is enough.
- Compact defaults: `computer_get_window_state` defaults to `max_elements: 150`, `include_bounds: false`, `max_width: 1280`, and `format: "jpeg"` (OCR still runs on clean lossless pixels before JPEG encoding or annotation). Optional `region: { x, y, width, height }` crops output while retaining the full-window baseline in memory.
- Multi-step flows (2+ actions, polling, retries, or conditional branching): batch in one `computer_js` call instead of chaining individual MCP tools across turns. Prefer condition-driven waits (`sky.wait_for`, `sky.wait_for_change` diff crop, `sky.read_pixels` / `sky.wait_for_pixels`) over guessed fixed sleeps. Inside `computer_js`, `sky.*` capture calls default to `emit: false`; pass `emit: true` or call `emitImage(...)` only on the final frame you need to inspect. Output and return values are capped at 16,000 and 12,000 chars.

## Native Windows Apps Workflow

- Discover windows with `computer_list_apps` or `computer_list_windows` (pass `include_system_overlays: true` for Windows Toast notifications, Quick Settings, tray popups, or untitled alert modals).
- Observe non-intrusively with `computer_get_window_state` (WGC/PrintWindow occluded-safe; returns `screenshots[].id`, password-redacted `[password]` UIA tree, `imeState`, `ocrLanguage`, `screenCurtain`, and `warnings`).
- Act UIA-first: `computer_click({ window_id, element_index })` or live selector `computer_click({ window_id, target: { name, role, automationId } })` (requires `window_id`; simple left-click tries pure UIA Invoke/Toggle/Select/Expand first without stealing focus), `computer_set_value` (`element_index` or `target`), semantic `computer_secondary_action` (`element_index` or `target`), or `computer_type` (pass `sensitive: true` for passwords, PINs, or tokens so the clipboard is never touched; pass `restore_focus: true` to return prior focus). Wait cleanly with `computer_wait` (`target` + `state: "visible"|"enabled"|"gone"`, or `after_screenshot_id` diff crop) and check `postActionSummary` for focus changes or newly opened dialogs.
- Screen Curtain privacy: never disable or flash Sense Reader (`xvsrd.exe`, `Ctrl+Alt+\`) or NVDA (`NVDA+Ctrl+Esc`) Screen Curtain. `Ctrl+Alt+\`, `Insert+*` (except standard 2-key `Ctrl+Insert` / `Shift+Insert`), and `CapsLock+*` chords are blocked in code unless `allow_screen_reader_keys: true` is passed after explicit user permission. Never rely on mouse fallbacks under Sense Reader Screen Curtain (use UIA semantic actions or `Focus` + keyboard navigation); under NVDA Screen Curtain (`blocksMouseClicks: false`, detected non-intrusively from persisted `nvda.ini` without touching Magnification API), prefer UIA/WGC and avoid full-desktop `computer_screenshot`, though window WGC capture and mouse input still work for non-UIA apps/games.
- Recovery, emergency stop, and UIPI: pressing the physical emergency stop key (`Esc` by default while automation is running, configurable via `COMPUTER_USE_EMERGENCY_STOP_KEY=esc|pause|scrolllock|off`; injected `SendInput` keys are ignored) immediately cancels active calls and releases held inputs without visual overlays. You can also call `computer_release_all_inputs` (`release_common_modifiers: true` if needed). Elevated windows (`isElevated: true`) reject non-admin `SendInput` with `UIPI_ELEVATED_TARGET`. Errors include structured `code`, `operation`, and `outcome` (`"none" | "unknown"`).

## Games and Non-UIA Visual UIs

- Limit game tools to single-player, offline, or non-anti-cheat titles.
- Observe with `computer_get_window_state({ window_id, include_text: false, prefer_wgc: true })` and `computer_inspect_region({ window_id, region: "dialog_bottom" | "subtitle" | "hud_top" | "minimap_tr" | ..., zoom: 2.0, include_ocr: true, ocr_lang: "ko" })`. Check `imeState` before sending letter keys (`WASD`).
- Control with `computer_press_key({ scancode: true, hold_ms: 65 })`, `computer_hold_key`, `computer_mouse_relative`, and `computer_sequence`.

## Screen-Reader Visual Reporting Style

Apply this format when describing screens, popups, notifications, charts, or game visuals to the user:

- Start with a 1-2 sentence core summary of what is on screen right now.
- Follow with concise spoken-friendly bullets for key choices, buttons, values, or dialogue text.
- Skip raw pixel coordinates, verbose markdown tables, and decorative icon lists unless explicitly requested.
