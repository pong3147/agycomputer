---
name: cdp-browser
description: Control Chrome or Edge over Playwright CDP (scripts/cdp_helper.py) specifically for Korean portals and sites requiring local certificates or security modules, with full iframe targeting and password redaction. Do not use for general or logged-in web browsing (use ego-browser) or native Windows desktop apps (use computer-use).
---

# CDP Browser Automation (Certificates and Local Security Modules)

Use this skill only for regular Chrome or Edge sessions that require local certificates, ActiveX/security plugins, or strict iframe control via Playwright CDP. For general or already-logged-in web browsing, prefer ego-browser. For native Windows desktop apps and games, use the computer-use skill.

## Script Location

Run via run_command using Python 3.10+ with playwright installed:

- Installed plugin path: `python %USERPROFILE%\.gemini\config\plugins\computer-use\scripts\cdp_helper.py <command>`
- From repository root: `python scripts/cdp_helper.py <command>`

## Interactive Desktop Warning

- run_command may execute on a non-interactive Windows desktop. Calling `cdp_helper.py launch` from run_command can open Chrome or Edge on an invisible desktop the user cannot see or interact with.
- Prefer attaching to an already-open Chrome or Edge debugging port (`http://127.0.0.1:9222`) launched on the user's interactive desktop with `--remote-debugging-port=9222` and a dedicated `--user-data-dir`, and verify reachability with `tabs` first.
- When `launch` is explicitly used, Chrome and Edge use separate isolated temp profiles (`%TEMP%\antigravity_cdp_profile_chrome` vs `%TEMP%\antigravity_cdp_profile_edge`) and poll `/json/version` until ready.

## Core Commands and Flags

- List tabs: `tabs`
- Inspect iframes in a tab: `frames` (returns `index`, `name`, `url`, `isMain`)
- Target a specific iframe: `--frame <index|name_or_url_substring>` on `snapshot`, `eval`, `click`, or `fill` (`--frame` takes precedence over `--all-frames`)
- Sweep every frame: `--all-frames` on `snapshot`, `eval`, `click`, or `fill`
- Default matching: `click` and `fill` automatically search main and child frames, prefer visible enabled matches, and report `matchCount`, `warning` on multiple matches, and post-action `url` and `title`
- Prevent hangs on slow pages or JS alerts: pass `--timeout <ms>` (default 10000)

## Security and Encoding Guardrails

- Endpoint restriction: `--endpoint` defaults to `http://127.0.0.1:9222` and allows only loopback hosts (`127.0.0.1`, `localhost`, `[::1]`) unless `--allow-remote-endpoint` is explicitly passed.
- Password and OTP redaction: `cdp_helper.py` never reads values from `<input type="password">` or password/OTP `autocomplete` fields across the main frame and child iframes (`isPassword: true`, `value: "[REDACTED]"`).
- UTF-8 safety: stdio is reconfigured to UTF-8 to avoid `cp949` crashes on Korean text, zero-width spaces, or symbols.
