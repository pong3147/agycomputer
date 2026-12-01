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

  # 6. Click or fill selector (auto-searches child frames if not in main frame)
  python cdp_helper.py click --selector "button:has-text('확인')" [--tab 0] [--frame <idx|substr>] [--all-frames]
  python cdp_helper.py fill --selector "input[name='q']" --text "검색어" [--enter] [--tab 0] [--frame <idx|substr>] [--all-frames]

  # 7. Launch Chrome or Edge with remote debugging on an isolated or chosen profile
  python cdp_helper.py launch [--browser chrome|edge] [--port 9222] [--url "https://..."]
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request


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


def pick_page(browser, tab_index: int, match: str | None):
    pages = [p for ctx in browser.contexts for p in ctx.pages]
    if not pages:
        raise RuntimeError("No open pages found in CDP browser.")
    if match:
        m = match.lower()
        for p in pages:
            try:
                if m in (p.url or "").lower() or m in (p.title() or "").lower():
                    return p
            except Exception:
                pass
        raise RuntimeError(f"No tab matching '{match}'.")
    if 0 <= tab_index < len(pages):
        return pages[tab_index]
    return pages[0]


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


def pick_frame(page, frame_spec: str | None):
    frames = list(getattr(page, "frames", []) or [])
    if not frames:
        raise RuntimeError("Page exposes no frames.")
    if frame_spec is None or str(frame_spec).strip() == "":
        return getattr(page, "main_frame", None) or frames[0]

    spec = str(frame_spec).strip()
    if spec.isdigit() or (spec.startswith("-") and spec[1:].isdigit()):
        idx = int(spec)
        if 0 <= idx < len(frames):
            return frames[idx]
        raise RuntimeError(f"Frame index {idx} out of range (0..{len(frames) - 1}).")

    needle = spec.lower()
    for f in frames:
        name = (getattr(f, "name", "") or "").lower()
        url = (getattr(f, "url", "") or "").lower()
        if needle in name or needle in url:
            return f
    raise RuntimeError(f"No frame matching '{frame_spec}'.")


SNAPSHOT_FRAME_JS = """() => {
    const els = [];
    const nodes = document.querySelectorAll('a,button,input,textarea,select,[role="button"],[role="link"],[role="tab"],[role="menuitem"]');
    let idx = 0;
    for (const el of nodes) {
        const r = el.getBoundingClientRect();
        if (r.width <= 0 || r.height <= 0) continue;
        const label = (el.getAttribute('aria-label') || el.innerText || el.value || el.placeholder || el.title || '').trim().replace(/\\s+/g, ' ').slice(0, 80);
        els.push({ idx: idx++, tag: el.tagName.toLowerCase(), role: el.getAttribute('role') || '', label, id: el.id || '' });
        if (idx >= 150) break;
    }
    const text = (document.body ? document.body.innerText : '').replace(/\\n{3,}/g, '\\n\\n').slice(0, 4000);
    return { title: document.title, url: location.href, text, interactive: els };
}"""


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Playwright CDP helper for Chrome/Edge")
    sub = parser.add_subparsers(dest="cmd", required=True)

    def add_common(p, with_frame: bool = False):
        p.add_argument("--endpoint", default="http://127.0.0.1:9222")
        p.add_argument("--tab", type=int, default=0)
        p.add_argument("--match", default=None)
        if with_frame:
            p.add_argument("--frame", default=None, help="Target frame index or substring of frame name/URL.")
            p.add_argument("--all-frames", action="store_true", help="Inspect or search across all frames in the tab.")

    p_tabs = sub.add_parser("tabs")
    p_tabs.add_argument("--endpoint", default="http://127.0.0.1:9222")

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
    p_launch.add_argument("--user-data-dir", default=os.path.join(tempfile.gettempdir(), "antigravity_cdp_profile"))
    p_launch.add_argument("--url", default="about:blank")

    return parser


def resolve_locator(page, selector: str, frame_spec: str | None, all_frames: bool):
    if frame_spec is not None:
        target = pick_frame(page, frame_spec)
        return target.locator(selector).first, getattr(target, "url", "")

    main_frame = getattr(page, "main_frame", None) or page
    loc = main_frame.locator(selector)
    if not all_frames and loc.count() > 0:
        return loc.first, getattr(main_frame, "url", "")

    for f in getattr(page, "frames", []) or []:
        try:
            f_loc = f.locator(selector)
            if f_loc.count() > 0:
                return f_loc.first, getattr(f, "url", "")
        except Exception:
            pass

    return loc.first, getattr(main_frame, "url", "")


def main(argv=None):
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.cmd == "launch":
        exe = find_browser_exe(args.browser)
        os.makedirs(args.user_data_dir, exist_ok=True)
        cmd = [
            exe,
            f"--remote-debugging-port={args.port}",
            f"--user-data-dir={args.user_data_dir}",
            "--no-first-run",
            args.url,
        ]
        subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        print(json.dumps({"status": "ok", "browser": args.browser, "endpoint": f"http://127.0.0.1:{args.port}", "userDataDir": args.user_data_dir}, ensure_ascii=False))
        return

    if args.cmd == "tabs":
        endpoint = args.endpoint.rstrip("/")
        try:
            with urllib.request.urlopen(f"{endpoint}/json/list", timeout=5) as resp:
                targets = json.loads(resp.read().decode("utf-8"))
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            raise RuntimeError(
                f"Could not connect to CDP endpoint '{endpoint}': {exc}. "
                f"Launch Chrome/Edge with --remote-debugging-port (e.g. `python cdp_helper.py launch --browser edge --port 9222`) "
                f"and verify the port is reachable from this shell."
            ) from exc

        pages = [
            {"index": i, "title": t.get("title"), "url": t.get("url"), "type": t.get("type")}
            for i, t in enumerate([x for x in targets if x.get("type") == "page"])
        ]
        print(json.dumps({"status": "ok", "tabs": pages}, ensure_ascii=False, indent=2))
        return

    try:
        from playwright.sync_api import sync_playwright
    except ImportError as exc:
        raise RuntimeError(
            "Playwright Python package is not installed. Run `pip install playwright` to use CDP page commands."
        ) from exc

    with sync_playwright() as p:
        browser = p.chromium.connect_over_cdp(args.endpoint)
        try:
            page = pick_page(browser, args.tab, args.match)
            if args.cmd == "frames":
                print(json.dumps({
                    "status": "ok",
                    "url": page.url,
                    "title": page.title(),
                    "frames": list_frames_summary(page),
                }, ensure_ascii=False, indent=2))
            elif args.cmd == "snapshot":
                frames_summary = list_frames_summary(page)
                if args.all_frames:
                    frame_snapshots = []
                    for idx, f in enumerate(page.frames):
                        try:
                            snap = f.evaluate(SNAPSHOT_FRAME_JS)
                            snap["frameIndex"] = idx
                            snap["frameName"] = f.name or ""
                            frame_snapshots.append(snap)
                        except Exception as exc:
                            frame_snapshots.append({"frameIndex": idx, "frameName": f.name or "", "url": f.url, "error": str(exc)})
                    print(json.dumps({"status": "ok", "frames": frames_summary, "frameSnapshots": frame_snapshots}, ensure_ascii=False, indent=2))
                else:
                    target = pick_frame(page, args.frame)
                    info = target.evaluate(SNAPSHOT_FRAME_JS)
                    info["frames"] = frames_summary
                    print(json.dumps({"status": "ok", "snapshot": info}, ensure_ascii=False, indent=2))
            elif args.cmd == "screenshot":
                out = os.path.abspath(args.out)
                os.makedirs(os.path.dirname(out), exist_ok=True)
                page.screenshot(path=out, full_page=args.full_page)
                print(json.dumps({"status": "ok", "path": out.replace("\\", "/"), "url": page.url, "title": page.title()}, ensure_ascii=False))
            elif args.cmd == "eval":
                if args.all_frames:
                    results = []
                    for idx, f in enumerate(page.frames):
                        try:
                            results.append({"frameIndex": idx, "url": f.url, "result": f.evaluate(args.expr)})
                        except Exception as exc:
                            results.append({"frameIndex": idx, "url": f.url, "error": str(exc)})
                    print(json.dumps({"status": "ok", "results": results}, ensure_ascii=False, indent=2))
                else:
                    target = pick_frame(page, args.frame)
                    res = target.evaluate(args.expr)
                    print(json.dumps({"status": "ok", "frameUrl": target.url, "result": res}, ensure_ascii=False, indent=2))
            elif args.cmd == "click":
                loc, frame_url = resolve_locator(page, args.selector, args.frame, args.all_frames)
                loc.click(timeout=5000)
                print(json.dumps({"status": "ok", "clicked": args.selector, "frameUrl": frame_url}, ensure_ascii=False))
            elif args.cmd == "fill":
                loc, frame_url = resolve_locator(page, args.selector, args.frame, args.all_frames)
                loc.fill(args.text, timeout=5000)
                if args.enter:
                    loc.press("Enter")
                print(json.dumps({"status": "ok", "filled": args.selector, "frameUrl": frame_url}, ensure_ascii=False))
        finally:
            browser.close()


if __name__ == "__main__":
    try:
        main()
    except Exception as e:
        print(json.dumps({"status": "error", "message": str(e)}, ensure_ascii=False), file=sys.stderr)
        sys.exit(1)
