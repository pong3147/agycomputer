---
name: computer-use
description: Native Windows Desktop GUI, visual assistance, and game automation skill (Window2 v3 architecture). Use when the user asks you to see or describe their screen (screen-reader/TTS-friendly), read inaccessible popups/images/game HUDs/minimaps/dialogues via zoomed OCR, control native Windows apps via UIA v3 or WGC, operate games with scan-code key holds / 3D relative camera look / action sequences, run batched JS automation in persistent computer_js REPL, or combine desktop tasks with ego lite / Playwright CDP web automation.
---

# Computer Use v3 (Windows Window2 + WGC + Game Assist + JS REPL)

Automate and visually assist across native Windows apps and games via the `computer-use-desktop` MCP server (`bin/ComputerUseServer.exe`), paired with **`ego-browser`** (`ego lite`) and Playwright CDP for web tasks.

> **Important:** Always call desktop tools through the `computer-use-desktop` MCP server (exposed as `computer-use-desktop` or namespaced such as `computer-use_computer-use-desktop` depending on Antigravity configuration; never invoke `ComputerUseServer.exe` via `run_command`, which executes in a sandboxed Windows desktop).

## Bundled Reference Docs
- `../../docs/guidance.md` — Workflow guide for native apps, **blind/screen-reader-friendly visual descriptions**, **game assistance** (WGC + zoomed OCR + scan codes + hold + 3D look), **`computer_js` persistent REPL**, and **`ego-browser` / Playwright CDP** web routing.
- `../../docs/api.md` — Full reference for all **21 MCP tools**, `computer_js` (`sky`) APIs, preset zoom regions, image `format`/`quality` options, and key chord conventions.
- `../../scripts/cdp_helper.py` — Playwright CDP helper for special Chrome/Edge sessions (e.g., local security modules / certificates), with `frames` listing and `--frame` / `--all-frames` iframe support.

## Quick Routing
1. **Web pages & visual web tasks:** Use the **`ego-browser`** skill (`ego lite`, preserves logged-in Chrome profile + isolated Task Spaces without hijacking user focus/mouse). Even when Sense Reader Screen Curtain is active, `ego-browser` runs cleanly without mouse-click interference. For special sites requiring regular Chrome/Edge + local security plugins, use `python scripts/cdp_helper.py` via CLI (`run_command`), ensuring the target browser's CDP port (e.g. `127.0.0.1:9222`) is reachable from the shell.
2. **Native Windows apps (accessible UI):** `computer_list_apps` / `computer_list_windows` → `computer_get_window_state` (WGC/PrintWindow occluded-safe, non-intrusive; reports `screenCurtain` if Sense Reader Screen Curtain is active) → `computer_click({ window_id, element_index })` (auto-falls back to UIA Invoke/Toggle/Select/Expand under Screen Curtain) / `computer_set_value` / `computer_secondary_action` / `computer_type`. Never disable Screen Curtain (`Ctrl+Alt+\`) without explicit user permission.
3. **Games & non-UIA visual UIs (single-player / offline / non-anti-cheat):** `computer_get_window_state({ window_id, include_text: false, prefer_wgc: true })` + `computer_inspect_region({ window_id, region: "dialog_bottom" | "minimap_tr" | ..., zoom: 2.0, include_ocr: true })` → `computer_press_key({ scancode: true, hold_ms: 65 })` / `computer_hold_key` / `computer_mouse_relative` / `computer_sequence`.
4. **Multi-step loops & conditional flows:** Use `computer_js` (persistent Node.js REPL with pre-bound `sky`, `write`, `emitImage`, `sleep`) to batch discovery, branching, retries, and state capture in one turn.

## Screen-Reader / TTS Reporting Style
When describing screens, menus, popups, charts, or game states to the user:
- Start with a **1–2 sentence core summary** of what is happening right now.
- Follow with concise, spoken-friendly bullets for **key choices, buttons, values, or dialogue text**.
- Skip raw pixel coordinates, verbose markdown tables, and decorative icon lists unless asked.
