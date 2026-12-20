#!/usr/bin/env python3
"""
Playwright CDP helper for attaching to an already-running Chrome/Edge browser
(for sites requiring special local security plugins/certificates that cannot run in ego lite).

Usage:
  # 1. Inspect open tabs on CDP endpoint (default http://127.0.0.1:9222)
  python cdp_helper.py tabs [--endpoint http://127.0.0.1:9222]

  # 2. List frames (including iframes) inside a tab
  python cdp_helper.py frames [--tab 0] [--match "url_or_title"]

  # 3. Snapshot visible text, title, URL, frames, and interactive elements
  python cdp_helper.py snapshot [--tab 0] [--match "url_or_title"] [--frame <idx|substr>] [--all-frames]

  # 4. Screenshot a tab
  python cdp_helper.py screenshot --out shot.png [--tab 0] [--full-page]

  # 5. Evaluate JS inside a tab or specific frame
  python cdp_helper.py eval --expr "document.title" [--tab 0] [--frame <idx|substr>] [--all-frames]

  # 6. Click or fill selector (prefers visible/enabled matches; auto-searches child frames)
  python cdp_helper.py click --selector "button:has-text('확인')" [--tab 0] [--frame <idx|substr>] [--all-frames]
  python cdp_helper.py fill --selector "input[name='q']" --text "검색어" [--enter] [--tab 0] [--frame <idx|substr>] [--all-frames]

  # 7. Launch Chrome or Edge with remote debugging on a browser-specific isolated profile
  python cdp_helper.py launch [--browser chrome|edge] [--port 9222] [--profile-dir <dir>] [--url "https://..."]
"""
import argparse
import ipaddress
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_TIMEOUT_MS = 10000
DEFAULT_LAUNCH_TIMEOUT_S = 15.0


def configure_utf8_stdio() -> None:
    """Reconfigure stdout/stderr to UTF-8 (errors='replace') so Korean/emoji/zero-width output never crashes on cp949."""
    for stream in (sys.stdout, sys.stderr):
        if stream is not None and hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass


def safe_print_json(payload: dict, *, file=None, indent: int | None = None) -> None:
    target = sys.stdout if file is None else file
    text = json.dumps(payload, ensure_ascii=False, indent=indent)
    try:
        print(text, file=target)
    except UnicodeEncodeError:
        enc = getattr(target, "encoding", None) or "utf-8"
        safe_text = text.encode(enc, errors="replace").decode(enc, errors="replace")
        print(safe_text, file=target)


def validate_endpoint(endpoint: str, allow_remote: bool = False) -> str:
    """Validate CDP endpoint scheme (http/https) and loopback host unless allow_remote=True."""
    if not endpoint or not isinstance(endpoint, str):
        raise ValueError("CDP endpoint must be a non-empty http(s) URL.")
    cleaned = endpoint.strip().rstrip("/")
    parsed = urllib.parse.urlparse(cleaned)
    scheme = (parsed.scheme or "").lower()
    if scheme not in ("http", "https"):
        raise ValueError(
            f"Unsupported CDP endpoint scheme '{parsed.scheme or '(none)'}' in '{endpoint}'. "
            f"Only 'http://' and 'https://' endpoints are allowed."
        )
    hostname = parsed.hostname
    if not hostname:
        raise ValueError(f"Invalid CDP endpoint '{endpoint}': missing hostname.")

    # Validate explicit port if provided
    try:
        port = parsed.port
    except ValueError as exc:
        raise ValueError(f"Invalid port in CDP endpoint '{endpoint}': {exc}") from exc
    if port is not None and not (1 <= port <= 65535):
        raise ValueError(f"Invalid port {port} in CDP endpoint '{endpoint}'.")

    if not allow_remote:
        host_lower = hostname.lower()
        is_loopback = host_lower == "localhost"
        if not is_loopback:
            try:
                is_loopback = ipaddress.ip_address(host_lower).is_loopback
            except ValueError:
                is_loopback = False
        if not is_loopback:
            raise ValueError(
                f"Refusing non-loopback CDP endpoint '{endpoint}' (host '{hostname}'). "
                f"Use a loopback host (127.0.0.1, localhost, [::1]) or pass --allow-remote-endpoint explicitly."
            )

    return cleaned


def default_profile_dir(browser: str) -> str:
    b = (browser or "edge").lower()
    suffix = "chrome" if b == "chrome" else "edge"
    return os.path.join(tempfile.gettempdir(), f"antigravity_cdp_profile_{suffix}")


def find_browser_exe(browser: str) -> str:
    b = browser.lower()
    on_path = shutil.which("chrome" if b == "chrome" else "msedge")
    if on_path:
        return on_path
    pf = os.environ.get("PROGRAMFILES", "")
    pf86 = os.environ.get("PROGRAMFILES(X86)", "")
    local = os.environ.get("LOCALAPPDATA", "")
    rel = (
        os.path.join("Google", "Chrome", "Application", "chrome.exe")
        if b == "chrome"
        else os.path.join("Microsoft", "Edge", "Application", "msedge.exe")
    )
    for base in (pf, pf86, local):
        if not base:
            continue
        candidate = os.path.join(base, rel)
        if os.path.exists(candidate):
            return candidate
    raise FileNotFoundError(f"Could not locate {browser} executable.")


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise urllib.error.HTTPError(
            req.full_url,
            code,
            f"Unexpected HTTP redirect ({code}) from CDP endpoint to '{newurl}'",
            headers,
            fp,
        )


_NO_PROXY_OPENER = urllib.request.build_opener(
    urllib.request.ProxyHandler({}),
    _NoRedirectHandler(),
)


def validate_launch_url(url: str) -> str:
    if not isinstance(url, str):
        raise ValueError("Invalid --url: must be a string.")
    trimmed = url.strip()
    if not trimmed:
        raise ValueError("Invalid --url: cannot be empty.")
    if any(ch in trimmed for ch in ("\0", "\r", "\n")):
        raise ValueError("Invalid --url: control characters are not allowed.")
    if trimmed.startswith("-"):
        raise ValueError(f"Invalid --url '{trimmed}': URL must not start with '-' (CLI flag injection blocked).")
    if trimmed.lower() == "about:blank":
        return "about:blank"
    parsed = urllib.parse.urlparse(trimmed)
    scheme = (parsed.scheme or "").lower()
    if scheme not in ("http", "https") or not parsed.netloc:
        raise ValueError(
            f"Unsupported --url '{trimmed}': only http://, https://, and about:blank are allowed."
        )
    return trimmed


_WINDOWS_DOS_RESERVED_NAMES = frozenset(
    {"CON", "PRN", "AUX", "NUL"}
    | {f"COM{i}" for i in range(1, 10)}
    | {f"LPT{i}" for i in range(1, 10)}
)


def _is_disallowed_windows_reparse_point(path: str) -> bool:
    if os.name != "nt":
        return False
    try:
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.GetFileAttributesW.argtypes = [wintypes.LPCWSTR]
        kernel32.GetFileAttributesW.restype = wintypes.DWORD
        attrs = kernel32.GetFileAttributesW(path)
        INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF
        FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400
        if attrs == INVALID_FILE_ATTRIBUTES or (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0:
            return False

        class WIN32_FIND_DATAW(ctypes.Structure):
            _fields_ = [
                ("dwFileAttributes", wintypes.DWORD),
                ("ftCreationTime", wintypes.FILETIME),
                ("ftLastAccessTime", wintypes.FILETIME),
                ("ftLastWriteTime", wintypes.FILETIME),
                ("nFileSizeHigh", wintypes.DWORD),
                ("nFileSizeLow", wintypes.DWORD),
                ("dwReserved0", wintypes.DWORD),
                ("dwReserved1", wintypes.DWORD),
                ("cFileName", wintypes.WCHAR * 260),
                ("cAlternateFileName", wintypes.WCHAR * 14),
            ]

        kernel32.FindFirstFileW.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(WIN32_FIND_DATAW)]
        kernel32.FindFirstFileW.restype = wintypes.HANDLE
        kernel32.FindClose.argtypes = [wintypes.HANDLE]
        kernel32.FindClose.restype = wintypes.BOOL

        find_data = WIN32_FIND_DATAW()
        clean = path.rstrip("\\/")
        h = kernel32.FindFirstFileW(clean, ctypes.byref(find_data))
        INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
        if h == INVALID_HANDLE_VALUE:
            return True
        try:
            tag = int(find_data.dwReserved0) & 0xFFFFFFFF
            # Allow OneDrive / Cloud Files placeholders while blocking symlinks and NTFS junctions.
            if tag == 0x80000021 or (tag & 0xFFFF0FFF) == 0x9000001A:
                return False
            return True
        finally:
            kernel32.FindClose(h)
    except Exception:
        return False


def validate_screenshot_out_path(path_str: str) -> str:
    if not isinstance(path_str, str) or not path_str.strip():
        raise ValueError("Invalid --out path: cannot be empty.")
    trimmed = path_str.strip()
    if "\0" in trimmed:
        raise ValueError("Invalid --out path: NUL character is not allowed.")
    if (
        trimmed.startswith("\\\\")
        or trimmed.startswith("//")
        or trimmed.startswith("\\/")
        or trimmed.startswith("/\\")
        or trimmed.startswith("\\??\\")
        or trimmed.startswith("\\\\.\\")
    ):
        raise ValueError(f"Invalid --out path '{trimmed}': UNC and device paths are not allowed.")

    if os.name == "nt":
        # Block NTFS Alternate Data Streams (any colon after the drive letter prefix).
        after_drive = trimmed[2:] if len(trimmed) >= 2 and trimmed[0].isalpha() and trimmed[1] == ":" else trimmed
        if ":" in after_drive:
            raise ValueError(f"Invalid --out path '{trimmed}': alternate data streams are not allowed.")

    abs_path = os.path.abspath(trimmed)
    ext = os.path.splitext(abs_path)[1].lower()
    if ext not in (".png", ".jpg", ".jpeg"):
        raise ValueError(
            f"Invalid --out extension '{ext}': only '.png', '.jpg', and '.jpeg' are allowed."
        )

    # Reject Windows DOS reserved device names (CON, PRN, AUX, NUL, COM1..9, LPT1..9) in any path segment.
    for seg in abs_path.replace("/", "\\").split("\\"):
        if not seg or (len(seg) == 2 and seg[1] == ":"):
            continue
        stem = seg.split(".", 1)[0].rstrip(" ").upper()
        if stem in _WINDOWS_DOS_RESERVED_NAMES:
            raise ValueError(f"Invalid --out path '{trimmed}': Windows reserved device name '{seg}' is not allowed.")

    if os.path.isdir(abs_path):
        raise ValueError(f"Invalid --out path '{abs_path}': target is an existing directory.")
    if os.path.islink(abs_path) or _is_disallowed_windows_reparse_point(abs_path):
        raise ValueError(f"Invalid --out path '{abs_path}': symlinks and junctions are not allowed.")

    cur_dir = os.path.dirname(abs_path)
    while cur_dir:
        if os.path.islink(cur_dir) or _is_disallowed_windows_reparse_point(cur_dir):
            raise ValueError(f"Invalid --out parent directory '{cur_dir}': symlinks and junctions are not allowed.")
        parent = os.path.dirname(cur_dir)
        if parent == cur_dir:
            break
        cur_dir = parent

    return abs_path


def fetch_cdp_json(url: str, timeout_s: float = 5.0):
    try:
        with _NO_PROXY_OPENER.open(url, timeout=timeout_s) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        raise RuntimeError(
            f"Could not connect to CDP endpoint '{url}': {exc}. "
            f"Launch Chrome/Edge with --remote-debugging-port (e.g. `python cdp_helper.py launch --browser edge --port 9222`) "
            f"and verify the port is reachable from this shell."
        ) from exc

    try:
        return json.loads(raw)
    except json.JSONDecodeError as exc:
        preview = raw[:120].replace("\n", " ")
        raise RuntimeError(
            f"Endpoint '{url}' did not return valid CDP JSON ({exc}). Response preview: {preview!r}"
        ) from exc


def fetch_cdp_page_targets(endpoint: str, timeout_s: float = 5.0) -> list[dict]:
    targets = fetch_cdp_json(f"{endpoint}/json/list", timeout_s=timeout_s)
    if not isinstance(targets, list):
        raise RuntimeError(
            f"CDP endpoint '{endpoint}/json/list' returned unexpected JSON type ({type(targets).__name__}); expected a list."
        )
    return [x for x in targets if isinstance(x, dict) and x.get("type") == "page"]


def poll_cdp_version(port: int, proc: subprocess.Popen | None, timeout_s: float = DEFAULT_LAUNCH_TIMEOUT_S) -> dict:
    url = f"http://127.0.0.1:{port}/json/version"
    deadline = time.monotonic() + max(0.5, float(timeout_s))
    last_err = ""
    while time.monotonic() < deadline:
        try:
            with _NO_PROXY_OPENER.open(url, timeout=1.5) as resp:
                raw = resp.read().decode("utf-8", errors="replace")
            data = json.loads(raw)
            if isinstance(data, dict) and (data.get("webSocketDebuggerUrl") or data.get("Browser")):
                return data
            last_err = f"Unexpected /json/version payload: {raw[:100]!r}"
        except Exception as exc:
            last_err = str(exc)

        if proc is not None and proc.poll() is not None:
            # Give a tiny grace check in case an existing browser process adopted the tab
            try:
                with _NO_PROXY_OPENER.open(url, timeout=1.0) as resp:
                    data = json.loads(resp.read().decode("utf-8", errors="replace"))
                if isinstance(data, dict) and (data.get("webSocketDebuggerUrl") or data.get("Browser")):
                    return data
            except Exception:
                pass
            raise RuntimeError(
                f"Browser exited early (code {proc.returncode}) and CDP port {port} did not open. "
                f"Another instance may already own that profile directory or Chrome/Edge blocked remote debugging on the default profile. "
                f"Last probe error: {last_err}"
            )
        time.sleep(0.25)

    raise RuntimeError(
        f"Timed out after {timeout_s:.1f}s waiting for CDP endpoint {url} to become ready. "
        f"Verify no existing browser process is holding the profile directory and that remote debugging is enabled. "
        f"Last probe error: {last_err}"
    )


def safe_page_title(page, timeout_ms: int = 3000) -> str:
    try:
        if hasattr(page, "locator"):
            return str(page.locator(":root").evaluate("() => document.title || ''", timeout=timeout_ms) or "")
    except Exception:
        pass
    try:
        return str(page.title() or "")
    except Exception:
        return ""


def safe_eval_frame(frame, expr: str, timeout_ms: int = DEFAULT_TIMEOUT_MS):
    if hasattr(frame, "locator"):
        return frame.locator(":root").evaluate(expr, timeout=timeout_ms)
    return frame.evaluate(expr)


def align_pages_with_cdp_targets(pages: list, cdp_page_targets: list[dict] | None) -> list:
    """Align Playwright page order with CDP /json/list page target order so --tab indices match `tabs`."""
    if not pages or not cdp_page_targets:
        return list(pages)

    remaining = list(pages)
    ordered = []
    for target in cdp_page_targets:
        t_url = target.get("url") or ""
        t_title = target.get("title") or ""
        url_matches = [p for p in remaining if (getattr(p, "url", "") or "") == t_url]
        chosen = None
        if len(url_matches) == 1:
            chosen = url_matches[0]
        elif len(url_matches) > 1:
            for p in url_matches:
                if safe_page_title(p, timeout_ms=1500) == t_title:
                    chosen = p
                    break
            if chosen is None:
                chosen = url_matches[0]
        if chosen is not None:
            ordered.append(chosen)
            remaining.remove(chosen)

    ordered.extend(remaining)
    return ordered


def _format_available_tabs(pages: list, timeout_ms: int = 1500) -> str:
    parts = []
    for i, p in enumerate(pages):
        url = getattr(p, "url", "") or ""
        title = safe_page_title(p, timeout_ms=timeout_ms)
        parts.append(f"[{i}] {title!r} ({url})")
    return "; ".join(parts) if parts else "(none)"


def pick_page(browser, tab_index: int, match: str | None, cdp_page_targets: list[dict] | None = None, timeout_ms: int = 3000):
    raw_pages = [p for ctx in browser.contexts for p in ctx.pages]
    if not raw_pages:
        raise RuntimeError("No open pages found in CDP browser.")
    pages = align_pages_with_cdp_targets(raw_pages, cdp_page_targets)

    if match:
        m = match.lower()
        for p in pages:
            try:
                url = (getattr(p, "url", "") or "").lower()
                title = safe_page_title(p, timeout_ms=timeout_ms).lower()
                if m in url or m in title:
                    return p
            except Exception:
                pass
        available = _format_available_tabs(pages, timeout_ms=min(timeout_ms, 1500))
        raise RuntimeError(f"No tab matching '{match}'. Available tabs: {available}")

    if 0 <= tab_index < len(pages):
        return pages[tab_index]

    available = _format_available_tabs(pages, timeout_ms=min(timeout_ms, 1500))
    raise RuntimeError(
        f"Tab index {tab_index} out of range (0..{len(pages) - 1}). Available tabs: {available}"
    )


def list_frames_summary(page) -> list[dict]:
    out = []
    main = getattr(page, "main_frame", None)
    for idx, f in enumerate(getattr(page, "frames", []) or []):
        try:
            name = getattr(f, "name", "") or ""
            url = getattr(f, "url", "") or ""
            out.append({"index": idx, "name": name, "url": url, "isMain": f == main})
        except Exception:
            pass
    return out


def _is_ascii_int(spec: str) -> bool:
    if not spec:
        return False
    if spec[0] == "-":
        return len(spec) > 1 and spec[1:].isascii() and spec[1:].isdigit()
    return spec.isascii() and spec.isdigit()


def pick_frame(page, frame_spec: str | None):
    frames = list(getattr(page, "frames", []) or [])
    if not frames:
        raise RuntimeError("Page exposes no frames.")
    if frame_spec is None or str(frame_spec).strip() == "":
        return getattr(page, "main_frame", None) or frames[0]

    spec = str(frame_spec).strip()
    is_int = _is_ascii_int(spec)
    parsed_idx = None
    if is_int:
        parsed_idx = int(spec)
        if 0 <= parsed_idx < len(frames):
            return frames[parsed_idx]

    needle = spec.lower()
    # Exact frame name match first, then substring match in name or URL
    for f in frames:
        name = (getattr(f, "name", "") or "").lower()
        if name == needle:
            return f
    for f in frames:
        name = (getattr(f, "name", "") or "").lower()
        url = (getattr(f, "url", "") or "").lower()
        if needle in name or needle in url:
            return f

    if is_int:
        raise RuntimeError(
            f"Frame index {parsed_idx} out of range (0..{len(frames) - 1}) and no frame matched '{frame_spec}'."
        )
    raise RuntimeError(f"No frame matching '{frame_spec}'.")


SNAPSHOT_FRAME_JS = """() => {
    const MAX_INTERACTIVE = 150;
    const MAX_TEXT = 4000;
    const clean = (s, maxLen = 120) => String(s || '').trim().replace(/\\s+/g, ' ').slice(0, maxLen);

    const isSensitiveField = (el) => {
        const tag = (el.tagName || '').toLowerCase();
        const role = String((el.getAttribute && el.getAttribute('role')) || '').toLowerCase().trim();
        const isEditable = (el.getAttribute && el.getAttribute('contenteditable') === 'true') || el.isContentEditable === true;
        const isTextLike = tag === 'input' || tag === 'textarea' || role === 'textbox' || isEditable;
        if (!isTextLike) return false;

        if (tag === 'input') {
            const rawType = (el.getAttribute && el.getAttribute('type')) || el.type || '';
            const type = String(rawType).toLowerCase().trim();
            if (type === 'password') return true;
        }
        const ac = String((el.getAttribute && el.getAttribute('autocomplete')) || '').toLowerCase();
        if (ac && (ac.includes('password') || ac.includes('one-time-code') || ac.includes('cc-number') || ac.includes('cc-csc'))) {
            return true;
        }
        if (typeof window !== 'undefined' && window.getComputedStyle) {
            const cs = window.getComputedStyle(el);
            if (cs) {
                const wts = String(cs.webkitTextSecurity || (cs.getPropertyValue && cs.getPropertyValue('-webkit-text-security')) || '').toLowerCase().trim();
                const ts = String((cs.getPropertyValue && cs.getPropertyValue('text-security')) || '').toLowerCase().trim();
                if ((wts && wts !== 'none') || (ts && ts !== 'none')) {
                    return true;
                }
            }
        }
        if (role === 'textbox' || isEditable) {
            const dataSens = String((el.getAttribute && el.getAttribute('data-sensitive')) || '').toLowerCase().trim();
            if (dataSens === 'true' || dataSens === '1') return true;
            const hint = [
                (el.getAttribute && el.getAttribute('aria-label')) || '',
                (el.getAttribute && el.getAttribute('name')) || '',
                el.id || '',
                (el.getAttribute && el.getAttribute('placeholder')) || '',
            ].join(' ').toLowerCase();
            if (/(?:password|passwd|passcode|otp|one[-_ ]?time|pin[-_ ]?code|비밀번호|보안카드|인증번호)/i.test(hint)) {
                return true;
            }
        }
        return false;
    };

    const resolveLabelledBy = (el) => {
        const ids = (el.getAttribute && el.getAttribute('aria-labelledby')) || '';
        if (!ids.trim()) return '';
        const parts = [];
        for (const id of ids.trim().split(/\\s+/)) {
            const ref = document.getElementById ? document.getElementById(id) : null;
            if (ref) {
                const txt = clean(ref.innerText || ref.textContent || '', 120);
                if (txt) parts.push(txt);
            }
        }
        return parts.join(' ');
    };

    const resolveAssociatedLabel = (el) => {
        const parts = [];
        if (el.labels && el.labels.length) {
            for (const lbl of el.labels) {
                const txt = clean(lbl.innerText || lbl.textContent || '', 120);
                if (txt) parts.push(txt);
            }
            if (parts.length) return parts.join(' ');
        }
        if (el.id && document.querySelectorAll) {
            const allLabels = document.querySelectorAll('label[for]');
            for (const lbl of allLabels) {
                if ((lbl.getAttribute && lbl.getAttribute('for')) === el.id) {
                    const txt = clean(lbl.innerText || lbl.textContent || '', 120);
                    if (txt) parts.push(txt);
                }
            }
            if (parts.length) return parts.join(' ');
        }
        if (el.closest) {
            const wrap = el.closest('label');
            if (wrap) {
                const txt = clean(wrap.innerText || wrap.textContent || '', 120);
                if (txt) return txt;
            }
        }
        return '';
    };

    const selector = 'a,button,input,textarea,select,[role="button"],[role="link"],[role="tab"],[role="menuitem"],[role="checkbox"],[role="radio"],[role="switch"],[role="combobox"],[role="textbox"],[role="option"],[contenteditable="true"]';
    const nodes = document.querySelectorAll(selector);
    const els = [];
    const sensitiveElements = typeof Set !== 'undefined' ? new Set() : null;
    const sensitiveTextSnippets = [];
    let totalInteractive = 0;

    for (const el of nodes) {
        const r = el.getBoundingClientRect ? el.getBoundingClientRect() : { width: 1, height: 1 };
        if (r.width <= 0 || r.height <= 0) continue;
        if (typeof window !== 'undefined' && window.getComputedStyle) {
            const cs = window.getComputedStyle(el);
            if (cs && (cs.display === 'none' || cs.visibility === 'hidden')) continue;
        }

        const tag = (el.tagName || '').toLowerCase();
        const role = (el.getAttribute && el.getAttribute('role')) || '';
        const type = (tag === 'input' || tag === 'button')
            ? String((el.getAttribute && el.getAttribute('type')) || el.type || '').toLowerCase().trim()
            : '';
        const sensitive = isSensitiveField(el);
        if (sensitive) {
            if (sensitiveElements) sensitiveElements.add(el);
            // Collect non-input sensitive element text (e.g. contenteditable PIN / webkit-text-security div)
            // so document.body text extraction redacts it without ever touching input/textarea .value.
            if (tag !== 'input' && tag !== 'textarea' && tag !== 'select') {
                const sTxt = String(el.innerText || el.textContent || '').trim();
                if (sTxt.length >= 2) sensitiveTextSnippets.push(sTxt);
            }
        }

        totalInteractive++;
        if (els.length >= MAX_INTERACTIVE) continue;

        const ariaLabel = clean((el.getAttribute && el.getAttribute('aria-label')) || '');
        const labelledBy = ariaLabel ? '' : resolveLabelledBy(el);
        const assocLabel = (ariaLabel || labelledBy) ? '' : resolveAssociatedLabel(el);

        let label = ariaLabel || labelledBy || assocLabel;
        if (!label) {
            if (tag === 'input') {
                if (!sensitive && (type === 'button' || type === 'submit' || type === 'reset')) {
                    label = clean(el.value || '');
                }
                if (!label) {
                    label = clean((el.getAttribute && el.getAttribute('placeholder')) || el.placeholder || '');
                }
                if (!label) {
                    label = clean((el.getAttribute && el.getAttribute('title')) || el.title || '');
                }
            } else if (tag === 'textarea' || tag === 'select') {
                label = clean((el.getAttribute && el.getAttribute('placeholder')) || el.placeholder || '')
                    || clean((el.getAttribute && el.getAttribute('title')) || el.title || '');
            } else if (sensitive) {
                label = clean((el.getAttribute && el.getAttribute('placeholder')) || '')
                    || clean((el.getAttribute && el.getAttribute('title')) || el.title || '');
            } else {
                label = clean(el.innerText || el.textContent || '')
                    || clean((el.getAttribute && el.getAttribute('title')) || el.title || '');
            }
        }

        const item = {
            idx: els.length,
            tag,
            role,
            label,
            id: el.id || '',
            name: (el.getAttribute && el.getAttribute('name')) || '',
            disabled: Boolean(el.disabled || (el.getAttribute && el.getAttribute('aria-disabled') === 'true'))
        };
        if (type) item.type = type;

        if (sensitive) {
            // CRITICAL: Never access el.value on password / OTP fields
            item.isPassword = true;
            item.value = '[REDACTED]';
        } else if (tag === 'input' && type !== 'checkbox' && type !== 'radio' && type !== 'button' && type !== 'submit' && type !== 'reset' && type !== 'hidden') {
            const val = clean(el.value || '', 120);
            if (val) item.value = val;
        } else if (tag === 'textarea') {
            const val = clean(el.value || '', 120);
            if (val) item.value = val;
        } else if (tag === 'select') {
            const selOpt = (el.options && el.selectedIndex >= 0) ? el.options[el.selectedIndex] : null;
            const val = clean((selOpt && (selOpt.text || selOpt.value)) || el.value || '', 120);
            if (val) item.value = val;
        }

        if (tag === 'a') {
            const href = clean((el.getAttribute && el.getAttribute('href')) || '', 200);
            if (href) item.href = href;
        }

        const ariaChecked = el.getAttribute && el.getAttribute('aria-checked');
        if (tag === 'input' && (type === 'checkbox' || type === 'radio')) {
            item.checked = Boolean(el.checked);
        } else if (ariaChecked === 'true' || ariaChecked === 'false' || ariaChecked === 'mixed') {
            item.checked = ariaChecked === 'mixed' ? 'mixed' : (ariaChecked === 'true');
        }

        const ariaSelected = el.getAttribute && el.getAttribute('aria-selected');
        if (ariaSelected === 'true' || ariaSelected === 'false') {
            item.selected = ariaSelected === 'true';
        }

        const ariaExpanded = el.getAttribute && el.getAttribute('aria-expanded');
        if (ariaExpanded === 'true' || ariaExpanded === 'false') {
            item.expanded = ariaExpanded === 'true';
        }

        const ariaInvalid = el.getAttribute && el.getAttribute('aria-invalid');
        if (ariaInvalid && ariaInvalid !== 'false') {
            item.ariaInvalid = ariaInvalid === 'true' ? true : ariaInvalid;
        }

        els.push(item);
    }

    const extractSafeBodyText = () => {
        if (!document.body) return '';
        if (typeof document.createTreeWalker === 'function' && typeof NodeFilter !== 'undefined') {
            try {
                const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
                const chunks = [];
                const redactedParents = typeof Set !== 'undefined' ? new Set() : null;
                let node;
                while ((node = walker.nextNode())) {
                    let anc = node.parentElement || node.parentNode;
                    let skipHidden = false;
                    let sensitiveAnc = null;
                    while (anc && anc !== document.body) {
                        const atag = (anc.tagName || '').toLowerCase();
                        if (atag === 'script' || atag === 'style' || atag === 'noscript') {
                            skipHidden = true;
                            break;
                        }
                        if (typeof window !== 'undefined' && window.getComputedStyle) {
                            const acs = window.getComputedStyle(anc);
                            if (acs && (acs.display === 'none' || acs.visibility === 'hidden')) {
                                skipHidden = true;
                                break;
                            }
                        }
                        if ((sensitiveElements && sensitiveElements.has(anc)) || isSensitiveField(anc)) {
                            sensitiveAnc = anc;
                            break;
                        }
                        anc = anc.parentElement || anc.parentNode;
                    }
                    if (skipHidden) continue;
                    if (sensitiveAnc) {
                        if (!redactedParents || !redactedParents.has(sensitiveAnc)) {
                            if (redactedParents) redactedParents.add(sensitiveAnc);
                            chunks.push('[REDACTED]');
                        }
                        continue;
                    }
                    const txt = String(node.nodeValue || '').trim();
                    if (txt) chunks.push(txt);
                }
                return chunks.join('\\n');
            } catch {}
        }
        return String(document.body.innerText || document.body.textContent || '');
    };

    let rawText = extractSafeBodyText().replace(/\\n{3,}/g, '\\n\\n');
    if (sensitiveTextSnippets.length > 0 && rawText) {
        sensitiveTextSnippets.sort((a, b) => b.length - a.length);
        for (const snippet of sensitiveTextSnippets) {
            if (rawText.includes(snippet)) {
                rawText = rawText.split(snippet).join('[REDACTED]');
            }
        }
    }
    const truncatedCount = Math.max(0, totalInteractive - els.length);

    return {
        title: document.title || '',
        url: (typeof location !== 'undefined' && location.href) ? location.href : '',
        text: rawText.slice(0, MAX_TEXT),
        textTruncated: rawText.length > MAX_TEXT,
        interactive: els,
        totalInteractive,
        truncated: truncatedCount > 0,
        truncatedCount
    };
}"""


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Playwright CDP helper for Chrome/Edge")
    sub = parser.add_subparsers(dest="cmd", required=True)

    def add_common(p, with_frame: bool = False):
        p.add_argument("--endpoint", default="http://127.0.0.1:9222")
        p.add_argument(
            "--allow-remote-endpoint",
            action="store_true",
            help="Allow connecting to a non-loopback http(s) CDP endpoint.",
        )
        p.add_argument("--tab", type=int, default=0)
        p.add_argument("--match", default=None)
        p.add_argument(
            "--timeout",
            type=int,
            default=DEFAULT_TIMEOUT_MS,
            help=f"Timeout in milliseconds for CDP operations (default: {DEFAULT_TIMEOUT_MS}).",
        )
        if with_frame:
            p.add_argument("--frame", default=None, help="Target frame index or substring of frame name/URL (takes precedence over --all-frames).")
            p.add_argument("--all-frames", action="store_true", help="Inspect or search across all frames in the tab.")

    p_tabs = sub.add_parser("tabs")
    p_tabs.add_argument("--endpoint", default="http://127.0.0.1:9222")
    p_tabs.add_argument(
        "--allow-remote-endpoint",
        action="store_true",
        help="Allow querying a non-loopback http(s) CDP endpoint.",
    )
    p_tabs.add_argument("--timeout", type=int, default=5000)

    p_frames = sub.add_parser("frames")
    add_common(p_frames, with_frame=False)

    p_snap = sub.add_parser("snapshot")
    add_common(p_snap, with_frame=True)

    p_shot = sub.add_parser("screenshot")
    add_common(p_shot, with_frame=False)
    p_shot.add_argument("--out", default=os.path.join(tempfile.gettempdir(), "cdp_screenshot.png"))
    p_shot.add_argument("--full-page", action="store_true")

    p_eval = sub.add_parser("eval")
    add_common(p_eval, with_frame=True)
    p_eval.add_argument("--expr", required=True)

    p_click = sub.add_parser("click")
    add_common(p_click, with_frame=True)
    p_click.add_argument("--selector", required=True)

    p_fill = sub.add_parser("fill")
    add_common(p_fill, with_frame=True)
    p_fill.add_argument("--selector", required=True)
    p_fill.add_argument("--text", required=True)
    p_fill.add_argument("--enter", action="store_true")

    p_launch = sub.add_parser("launch")
    p_launch.add_argument("--browser", choices=["chrome", "edge"], default="edge")
    p_launch.add_argument("--port", type=int, default=9222)
    p_launch.add_argument(
        "--profile-dir",
        "--user-data-dir",
        dest="profile_dir",
        default=None,
        help="Browser user-data-dir profile path (defaults to browser-specific temp dir).",
    )
    p_launch.add_argument("--url", default="about:blank")
    p_launch.add_argument(
        "--launch-timeout",
        type=float,
        default=DEFAULT_LAUNCH_TIMEOUT_S,
        help=f"Seconds to wait for /json/version readiness (default: {DEFAULT_LAUNCH_TIMEOUT_S}).",
    )

    return parser


def _inspect_frame_matches(frame, selector: str) -> tuple[list, list]:
    """Return (visible_enabled_locators, visible_any_locators) in a frame without throwing on detached frames."""
    visible_enabled = []
    visible_any = []
    try:
        loc = frame.locator(selector)
        count = loc.count()
    except Exception:
        return visible_enabled, visible_any

    # Inspect up to 25 matches per frame to avoid O(N) explosion on broad selectors
    cap = min(count, 25)
    for i in range(cap):
        cand = loc.nth(i)
        try:
            try:
                is_vis = cand.is_visible(timeout=500)
            except TypeError:
                is_vis = cand.is_visible()
        except Exception:
            is_vis = False
        if not is_vis:
            continue
        visible_any.append(cand)
        try:
            try:
                is_en = cand.is_enabled(timeout=500)
            except TypeError:
                is_en = cand.is_enabled()
        except Exception:
            is_en = False
        if is_en:
            visible_enabled.append(cand)
    return visible_enabled, visible_any


def resolve_locator(
    page,
    selector: str,
    frame_spec: str | None,
    all_frames: bool,
    timeout_ms: int = 5000,
    poll_interval_s: float = 0.1,
):
    """
    Resolve a selector to (locator, frame_url, match_count, warning).

    Precedence:
    - Explicit --frame ALWAYS wins over --all-frames and restricts search to that single frame.
    - --all-frames scans all frames and aggregates total visible match count across frames.
    - Default (neither flag) checks main_frame first for visible/enabled matches, then child frames.
    - Visible+enabled matches always beat visible-disabled matches, and hidden matches in main_frame
      never hijack visible matches in child iframes.
    """
    deadline = time.monotonic() + max(0.0, timeout_ms / 1000.0)
    explicit_frame = frame_spec is not None and str(frame_spec).strip() != ""

    while True:
        if explicit_frame:
            target = pick_frame(page, frame_spec)
            ve, va = _inspect_frame_matches(target, selector)
            if ve:
                cnt = len(ve)
                warn = (
                    f"Selector '{selector}' matched {cnt} visible enabled elements in target frame; using first."
                    if cnt > 1
                    else None
                )
                return ve[0], getattr(target, "url", ""), cnt, warn
            if va:
                cnt = len(va)
                warn = (
                    f"Selector '{selector}' matched {cnt} visible (disabled) elements in target frame; using first."
                    if cnt > 1
                    else None
                )
                return va[0], getattr(target, "url", ""), cnt, warn
        elif all_frames:
            frames = list(getattr(page, "frames", []) or [])
            if not frames:
                main = getattr(page, "main_frame", None) or page
                frames = [main]
            all_ve = []
            all_va = []
            matched_frame_urls = []
            for f in frames:
                ve, va = _inspect_frame_matches(f, selector)
                if ve:
                    all_ve.extend((cand, getattr(f, "url", "")) for cand in ve)
                    matched_frame_urls.append(getattr(f, "url", ""))
                if va:
                    all_va.extend((cand, getattr(f, "url", "")) for cand in va)
            if all_ve:
                chosen, chosen_url = all_ve[0]
                cnt = len(all_ve)
                warn = (
                    f"Selector '{selector}' matched {cnt} visible elements across {len(set(matched_frame_urls))} frame(s); using first visible enabled match."
                    if cnt > 1
                    else None
                )
                return chosen, chosen_url, cnt, warn
            if all_va:
                chosen, chosen_url = all_va[0]
                cnt = len(all_va)
                warn = (
                    f"Selector '{selector}' matched {cnt} visible elements across frames; using first visible match."
                    if cnt > 1
                    else None
                )
                return chosen, chosen_url, cnt, warn
        else:
            main_frame = getattr(page, "main_frame", None) or page
            frames = list(getattr(page, "frames", []) or [])
            ordered_frames = [main_frame] + [f for f in frames if f != main_frame]

            first_visible_disabled = None
            for f in ordered_frames:
                ve, va = _inspect_frame_matches(f, selector)
                if ve:
                    cnt = len(ve)
                    warn = (
                        f"Selector '{selector}' matched {cnt} visible elements in frame '{getattr(f, 'url', '')}'; using first."
                        if cnt > 1
                        else None
                    )
                    return ve[0], getattr(f, "url", ""), cnt, warn
                if va and first_visible_disabled is None:
                    first_visible_disabled = (va[0], getattr(f, "url", ""), len(va))

            if first_visible_disabled is not None:
                chosen, chosen_url, cnt = first_visible_disabled
                warn = (
                    f"Selector '{selector}' matched {cnt} visible (disabled) elements; using first."
                    if cnt > 1
                    else None
                )
                return chosen, chosen_url, cnt, warn

        if time.monotonic() >= deadline:
            scope = f"frame '{frame_spec}'" if explicit_frame else ("all frames" if all_frames else "main or child frames")
            raise RuntimeError(
                f"No visible element matching selector '{selector}' found in {scope} within {timeout_ms}ms."
            )
        time.sleep(min(poll_interval_s, max(0.01, deadline - time.monotonic())))


def resolve_frame_mode(frame_spec: str | None, all_frames: bool) -> tuple[str | None, bool]:
    """Unified precedence across snapshot, eval, click, fill: explicit --frame always wins over --all-frames."""
    if frame_spec is not None and str(frame_spec).strip() != "":
        return str(frame_spec).strip(), False
    return None, bool(all_frames)


def run_snapshot(page, frame_spec: str | None, all_frames: bool, timeout_ms: int = DEFAULT_TIMEOUT_MS) -> dict:
    eff_frame, eff_all = resolve_frame_mode(frame_spec, all_frames)
    frames_summary = list_frames_summary(page)
    if eff_all:
        frame_snapshots = []
        for idx, f in enumerate(getattr(page, "frames", []) or []):
            try:
                snap = safe_eval_frame(f, SNAPSHOT_FRAME_JS, timeout_ms=timeout_ms)
                snap["frameIndex"] = idx
                snap["frameName"] = getattr(f, "name", "") or ""
                frame_snapshots.append(snap)
            except Exception as exc:
                frame_snapshots.append({
                    "frameIndex": idx,
                    "frameName": getattr(f, "name", "") or "",
                    "url": getattr(f, "url", "") or "",
                    "error": str(exc),
                })
        return {"status": "ok", "frames": frames_summary, "frameSnapshots": frame_snapshots}

    target = pick_frame(page, eff_frame)
    info = safe_eval_frame(target, SNAPSHOT_FRAME_JS, timeout_ms=timeout_ms)
    info["frames"] = frames_summary
    return {"status": "ok", "snapshot": info}


def run_eval(page, expr: str, frame_spec: str | None, all_frames: bool, timeout_ms: int = DEFAULT_TIMEOUT_MS) -> dict:
    eff_frame, eff_all = resolve_frame_mode(frame_spec, all_frames)
    if eff_all:
        results = []
        for idx, f in enumerate(getattr(page, "frames", []) or []):
            try:
                results.append({
                    "frameIndex": idx,
                    "url": getattr(f, "url", "") or "",
                    "result": safe_eval_frame(f, expr, timeout_ms=timeout_ms),
                })
            except Exception as exc:
                results.append({
                    "frameIndex": idx,
                    "url": getattr(f, "url", "") or "",
                    "error": str(exc),
                })
        return {"status": "ok", "results": results}

    target = pick_frame(page, eff_frame)
    res = safe_eval_frame(target, expr, timeout_ms=timeout_ms)
    return {"status": "ok", "frameUrl": getattr(target, "url", "") or "", "result": res}


def main(argv=None):
    configure_utf8_stdio()
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.cmd == "launch":
        if not (1 <= args.port <= 65535):
            raise ValueError(f"Invalid --port {args.port}; must be between 1 and 65535.")
        safe_url = validate_launch_url(args.url)
        exe = find_browser_exe(args.browser)
        profile_dir = args.profile_dir or default_profile_dir(args.browser)
        os.makedirs(profile_dir, exist_ok=True)
        cmd = [
            exe,
            f"--remote-debugging-port={args.port}",
            f"--user-data-dir={profile_dir}",
            "--no-first-run",
            "--",
            safe_url,
        ]
        popen_kwargs = {
            "stdout": subprocess.DEVNULL,
            "stderr": subprocess.DEVNULL,
            "stdin": subprocess.DEVNULL,
            "close_fds": True,
        }
        if os.name == "nt":
            popen_kwargs["creationflags"] = (
                subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS
            )
        proc = subprocess.Popen(cmd, **popen_kwargs)
        version_info = poll_cdp_version(args.port, proc, timeout_s=args.launch_timeout)
        safe_print_json({
            "status": "ok",
            "browser": args.browser,
            "endpoint": f"http://127.0.0.1:{args.port}",
            "userDataDir": profile_dir,
            "browserVersion": version_info.get("Browser", ""),
            "webSocketDebuggerUrl": version_info.get("webSocketDebuggerUrl", ""),
        })
        return

    endpoint = validate_endpoint(args.endpoint, allow_remote=getattr(args, "allow_remote_endpoint", False))
    timeout_ms = max(500, int(getattr(args, "timeout", DEFAULT_TIMEOUT_MS)))
    timeout_s = max(1.0, timeout_ms / 1000.0)

    if args.cmd == "tabs":
        page_targets = fetch_cdp_page_targets(endpoint, timeout_s=timeout_s)
        pages = [
            {"index": i, "title": t.get("title"), "url": t.get("url"), "type": t.get("type")}
            for i, t in enumerate(page_targets)
        ]
        safe_print_json({"status": "ok", "tabs": pages}, indent=2)
        return

    try:
        from playwright.sync_api import sync_playwright
    except ImportError as exc:
        raise RuntimeError(
            "Playwright Python package is not installed. Run `pip install playwright` to use CDP page commands."
        ) from exc

    # Fetch CDP /json/list targets first so tab indices match `tabs` output and unreachable endpoints give clear guidance
    cdp_page_targets = fetch_cdp_page_targets(endpoint, timeout_s=min(timeout_s, 5.0))

    with sync_playwright() as p:
        try:
            browser = p.chromium.connect_over_cdp(endpoint, timeout=timeout_ms)
        except Exception as exc:
            raise RuntimeError(
                f"Failed to connect Playwright over CDP to '{endpoint}' (timeout={timeout_ms}ms): {exc}. "
                f"Verify Chrome/Edge was launched with --remote-debugging-port."
            ) from exc

        try:
            page = pick_page(browser, args.tab, args.match, cdp_page_targets=cdp_page_targets, timeout_ms=min(timeout_ms, 5000))
            if hasattr(page, "set_default_timeout"):
                page.set_default_timeout(timeout_ms)
            if hasattr(page, "set_default_navigation_timeout"):
                page.set_default_navigation_timeout(timeout_ms)

            if args.cmd == "frames":
                safe_print_json({
                    "status": "ok",
                    "url": page.url,
                    "title": safe_page_title(page, timeout_ms=min(timeout_ms, 5000)),
                    "frames": list_frames_summary(page),
                }, indent=2)
            elif args.cmd == "snapshot":
                result = run_snapshot(page, args.frame, args.all_frames, timeout_ms=timeout_ms)
                safe_print_json(result, indent=2)
            elif args.cmd == "screenshot":
                out = validate_screenshot_out_path(args.out)
                os.makedirs(os.path.dirname(out), exist_ok=True)
                page.screenshot(path=out, full_page=args.full_page, timeout=timeout_ms)
                safe_print_json({
                    "status": "ok",
                    "path": out.replace("\\", "/"),
                    "url": page.url,
                    "title": safe_page_title(page, timeout_ms=min(timeout_ms, 5000)),
                })
            elif args.cmd == "eval":
                result = run_eval(page, args.expr, args.frame, args.all_frames, timeout_ms=timeout_ms)
                safe_print_json(result, indent=2)
            elif args.cmd == "click":
                eff_frame, eff_all = resolve_frame_mode(args.frame, args.all_frames)
                loc, frame_url, match_count, warning = resolve_locator(
                    page, args.selector, eff_frame, eff_all, timeout_ms=timeout_ms
                )
                loc.click(timeout=timeout_ms)
                payload = {
                    "status": "ok",
                    "clicked": args.selector,
                    "frameUrl": frame_url,
                    "matchCount": match_count,
                    "url": page.url,
                    "title": safe_page_title(page, timeout_ms=min(timeout_ms, 3000)),
                }
                if warning:
                    payload["warning"] = warning
                safe_print_json(payload)
            elif args.cmd == "fill":
                eff_frame, eff_all = resolve_frame_mode(args.frame, args.all_frames)
                loc, frame_url, match_count, warning = resolve_locator(
                    page, args.selector, eff_frame, eff_all, timeout_ms=timeout_ms
                )
                loc.fill(args.text, timeout=timeout_ms)
                if args.enter:
                    loc.press("Enter", timeout=timeout_ms)
                payload = {
                    "status": "ok",
                    "filled": args.selector,
                    "frameUrl": frame_url,
                    "matchCount": match_count,
                    "url": page.url,
                    "title": safe_page_title(page, timeout_ms=min(timeout_ms, 3000)),
                }
                if warning:
                    payload["warning"] = warning
                safe_print_json(payload)
        finally:
            browser.close()


if __name__ == "__main__":
    configure_utf8_stdio()
    try:
        main()
    except Exception as e:
        safe_print_json({"status": "error", "message": str(e)}, file=sys.stderr)
        sys.exit(1)
