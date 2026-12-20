import http.server
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
sys.path.insert(0, REPO_ROOT)
sys.path.insert(0, SCRIPTS_DIR)

import cdp_helper  # noqa: E402
import server as server_shim  # noqa: E402


class FakeLocator:
    def __init__(self, items):
        # items: list of dicts {"visible": bool, "enabled": bool, "id": str}
        self._items = items
        self.clicked = False
        self.filled = None

    def count(self):
        return len(self._items)

    def nth(self, idx):
        return FakeElementLocator(self._items[idx])


class FakeElementLocator:
    def __init__(self, item):
        self.item = item

    def is_visible(self):
        return bool(self.item.get("visible", True))

    def is_enabled(self):
        return bool(self.item.get("enabled", True))


class FakeFrame:
    def __init__(self, name, url, locators=None, eval_result=None):
        self.name = name
        self.url = url
        self._locators = locators or {}
        self._eval_result = eval_result
        self.eval_calls = []

    def locator(self, selector):
        if selector == ":root":
            return _FakeRootLocator(self)
        return FakeLocator(self._locators.get(selector, []))

    def evaluate(self, expr):
        self.eval_calls.append(expr)
        if callable(self._eval_result):
            return self._eval_result(expr)
        return self._eval_result


class _FakeRootLocator:
    def __init__(self, frame):
        self._frame = frame

    def evaluate(self, expr, timeout=None):
        return self._frame.evaluate(expr)


class FakePage:
    def __init__(self, frames, url="", title=""):
        self.frames = frames
        self.main_frame = frames[0] if frames else None
        self.url = url or (frames[0].url if frames else "")
        self._title = title

    def title(self):
        return self._title


class FakeContext:
    def __init__(self, pages):
        self.pages = pages


class FakeBrowser:
    def __init__(self, pages):
        self.contexts = [FakeContext(pages)]


def _get_unused_ephemeral_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def _start_mock_http_server(routes: dict[str, tuple[int, str, bytes]]):
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            entry = routes.get(self.path)
            if entry is None:
                self.send_response(404)
                self.end_headers()
                return
            status, content_type, body = entry
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, fmt, *args):
            return

    httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    port = httpd.server_address[1]
    thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    thread.start()
    return httpd, port


class CdpHelperTests(unittest.TestCase):
    def test_no_utf8_bom_on_python_files(self):
        for rel in ("server.py", os.path.join("scripts", "cdp_helper.py"), os.path.join("tests", "test_cdp_helper.py")):
            with open(os.path.join(REPO_ROOT, rel), "rb") as f:
                data = f.read(3)
            self.assertNotEqual(data, b"\xef\xbb\xbf", f"{rel} must not have UTF-8 BOM")

    def test_cli_parser_supports_frames_and_frame_flags(self):
        parser = cdp_helper.build_parser()
        args_frames = parser.parse_args(["frames", "--tab", "1", "--match", "portal"])
        self.assertEqual(args_frames.cmd, "frames")
        self.assertEqual(args_frames.tab, 1)

        args_snap = parser.parse_args(["snapshot", "--frame", "authFrame", "--all-frames"])
        self.assertEqual(args_snap.frame, "authFrame")
        self.assertTrue(args_snap.all_frames)

        args_click = parser.parse_args(["click", "--selector", "#btn", "--frame", "1"])
        self.assertEqual(args_click.frame, "1")

        args_launch = parser.parse_args(["launch", "--browser", "chrome", "--profile-dir", "C:\\tmp\\prof"])
        self.assertEqual(args_launch.browser, "chrome")
        self.assertEqual(args_launch.profile_dir, "C:\\tmp\\prof")

    def test_launch_default_profile_dirs_are_browser_specific(self):
        edge_dir = cdp_helper.default_profile_dir("edge")
        chrome_dir = cdp_helper.default_profile_dir("chrome")
        self.assertNotEqual(edge_dir, chrome_dir)
        self.assertTrue(edge_dir.endswith("antigravity_cdp_profile_edge"))
        self.assertTrue(chrome_dir.endswith("antigravity_cdp_profile_chrome"))

    def test_validate_endpoint_restricts_to_loopback_http(self):
        self.assertEqual(cdp_helper.validate_endpoint("http://127.0.0.1:9222/"), "http://127.0.0.1:9222")
        self.assertEqual(cdp_helper.validate_endpoint("http://localhost:9222"), "http://localhost:9222")
        self.assertEqual(cdp_helper.validate_endpoint("http://[::1]:9222"), "http://[::1]:9222")

        for bad in (
            "file:///C:/Windows/win.ini",
            "file:///etc/passwd",
            "ftp://127.0.0.1:9222",
            "http://example.com:9222",
            "http://169.254.169.254/latest/meta-data",
            "http://10.0.0.5:9222",
            "http://0.0.0.0:9222",
        ):
            with self.assertRaises(ValueError, msg=f"Expected rejection for {bad}"):
                cdp_helper.validate_endpoint(bad)

        # Remote http(s) allowed only with explicit opt-in; file:// always rejected
        self.assertEqual(
            cdp_helper.validate_endpoint("http://10.0.0.5:9222", allow_remote=True),
            "http://10.0.0.5:9222",
        )
        with self.assertRaises(ValueError):
            cdp_helper.validate_endpoint("file:///etc/passwd", allow_remote=True)

    def test_cli_rejects_file_and_remote_endpoints(self):
        for bad in ("file:///C:/Windows/win.ini", "http://example.com:9222"):
            proc = subprocess.run(
                [sys.executable, os.path.join(SCRIPTS_DIR, "cdp_helper.py"), "tabs", "--endpoint", bad],
                capture_output=True,
                timeout=10,
            )
            self.assertNotEqual(proc.returncode, 0)
            err = json.loads(proc.stderr.decode("utf-8").strip())
            self.assertEqual(err["status"], "error")

    def test_tabs_korean_zero_width_and_emoji_under_cp949_pythonutf8_0(self):
        title = "네이버 \u200b 공지 🎉"
        payload = json.dumps(
            [{"type": "page", "title": title, "url": "https://portal.example.kr/notice"}],
            ensure_ascii=False,
        ).encode("utf-8")
        httpd, port = _start_mock_http_server({"/json/list": (200, "application/json; charset=utf-8", payload)})
        try:
            env = os.environ.copy()
            env["PYTHONUTF8"] = "0"
            env.pop("PYTHONIOENCODING", None)
            proc = subprocess.run(
                [
                    sys.executable,
                    os.path.join(SCRIPTS_DIR, "cdp_helper.py"),
                    "tabs",
                    "--endpoint",
                    f"http://127.0.0.1:{port}",
                ],
                capture_output=True,
                env=env,
                timeout=10,
            )
            self.assertEqual(proc.returncode, 0, msg=f"stderr={proc.stderr!r}")
            out = json.loads(proc.stdout.decode("utf-8"))
            self.assertEqual(out["status"], "ok")
            self.assertEqual(len(out["tabs"]), 1)
            self.assertEqual(out["tabs"][0]["title"], title)
        finally:
            httpd.shutdown()
            httpd.server_close()

    def test_tabs_non_json_response_returns_clean_error(self):
        httpd, port = _start_mock_http_server({"/json/list": (200, "text/html", b"<html>Not CDP</html>")})
        try:
            proc = subprocess.run(
                [
                    sys.executable,
                    os.path.join(SCRIPTS_DIR, "cdp_helper.py"),
                    "tabs",
                    "--endpoint",
                    f"http://127.0.0.1:{port}",
                ],
                capture_output=True,
                timeout=10,
            )
            self.assertNotEqual(proc.returncode, 0)
            err = json.loads(proc.stderr.decode("utf-8").strip())
            self.assertEqual(err["status"], "error")
            self.assertIn("valid CDP JSON", err["message"])
        finally:
            httpd.shutdown()
            httpd.server_close()

    def test_tabs_unreachable_ephemeral_port_returns_clean_json_error(self):
        unused_port = _get_unused_ephemeral_port()
        proc = subprocess.run(
            [
                sys.executable,
                os.path.join(SCRIPTS_DIR, "cdp_helper.py"),
                "tabs",
                "--endpoint",
                f"http://127.0.0.1:{unused_port}",
                "--timeout",
                "1500",
            ],
            capture_output=True,
            timeout=10,
        )
        self.assertNotEqual(proc.returncode, 0)
        err = json.loads(proc.stderr.decode("utf-8").strip())
        self.assertEqual(err["status"], "error")
        self.assertIn("remote-debugging-port", err["message"])

    def test_poll_cdp_version_succeeds_against_mock_server(self):
        payload = json.dumps({
            "Browser": "Edg/135.0.0.0",
            "webSocketDebuggerUrl": "ws://127.0.0.1:9222/devtools/browser/test",
        }).encode("utf-8")
        httpd, port = _start_mock_http_server({"/json/version": (200, "application/json", payload)})
        try:
            info = cdp_helper.poll_cdp_version(port, proc=None, timeout_s=2.0)
            self.assertEqual(info["Browser"], "Edg/135.0.0.0")
        finally:
            httpd.shutdown()
            httpd.server_close()

    def test_pick_page_rejects_out_of_range_and_unmatched_without_fallback(self):
        p0 = FakePage([FakeFrame("", "https://a.example.kr")], url="https://a.example.kr", title="Tab A")
        p1 = FakePage([FakeFrame("", "https://b.example.kr")], url="https://b.example.kr", title="Tab B")
        browser = FakeBrowser([p0, p1])

        self.assertIs(cdp_helper.pick_page(browser, 0, None), p0)
        self.assertIs(cdp_helper.pick_page(browser, 1, None), p1)
        self.assertIs(cdp_helper.pick_page(browser, 0, "Tab B"), p1)

        with self.assertRaises(RuntimeError) as ctx_hi:
            cdp_helper.pick_page(browser, 5, None)
        self.assertIn("out of range", str(ctx_hi.exception))
        self.assertIn("Tab A", str(ctx_hi.exception))
        self.assertIn("Tab B", str(ctx_hi.exception))

        with self.assertRaises(RuntimeError) as ctx_neg:
            cdp_helper.pick_page(browser, -1, None)
        self.assertIn("out of range", str(ctx_neg.exception))

        with self.assertRaises(RuntimeError) as ctx_match:
            cdp_helper.pick_page(browser, 0, "nonexistent-tab")
        self.assertIn("Available tabs", str(ctx_match.exception))

        # Verify tab order aligns to /json/list targets
        cdp_targets = [
            {"type": "page", "url": "https://b.example.kr", "title": "Tab B"},
            {"type": "page", "url": "https://a.example.kr", "title": "Tab A"},
        ]
        self.assertIs(cdp_helper.pick_page(browser, 0, None, cdp_page_targets=cdp_targets), p1)
        self.assertIs(cdp_helper.pick_page(browser, 1, None, cdp_page_targets=cdp_targets), p0)

    def test_pick_frame_handles_unicode_digits_numeric_names_and_summary(self):
        f0 = FakeFrame("", "https://portal.example.kr/main")
        f1 = FakeFrame("authFrame", "https://cert.example.kr/sign")
        f2 = FakeFrame("2025", "https://portal.example.kr/notice/2025")
        page = FakePage([f0, f1, f2])

        summary = cdp_helper.list_frames_summary(page)
        self.assertEqual(len(summary), 3)
        self.assertTrue(summary[0]["isMain"])
        self.assertFalse(summary[1]["isMain"])

        self.assertIs(cdp_helper.pick_frame(page, None), f0)
        self.assertIs(cdp_helper.pick_frame(page, "1"), f1)
        self.assertIs(cdp_helper.pick_frame(page, "authFrame"), f1)
        self.assertIs(cdp_helper.pick_frame(page, "notice"), f2)
        # Numeric frame name beyond len(frames) resolves via name/URL match
        self.assertIs(cdp_helper.pick_frame(page, "2025"), f2)

        # Unicode superscript digit must NOT raise ValueError
        with self.assertRaises(RuntimeError) as ctx_uni:
            cdp_helper.pick_frame(page, "²")
        self.assertIn("No frame matching", str(ctx_uni.exception))

        with self.assertRaises(RuntimeError):
            cdp_helper.pick_frame(page, "99")
        with self.assertRaises(RuntimeError):
            cdp_helper.pick_frame(page, "nonexistent")

    def test_frame_precedence_over_all_frames_is_consistent(self):
        f0 = FakeFrame("", "https://portal.example.kr/main", eval_result={"frame": "main"})
        f1 = FakeFrame("authFrame", "https://cert.example.kr/sign", eval_result={"frame": "auth"})
        page = FakePage([f0, f1])

        self.assertEqual(cdp_helper.resolve_frame_mode("authFrame", True), ("authFrame", False))
        self.assertEqual(cdp_helper.resolve_frame_mode(None, True), (None, True))

        # snapshot: explicit --frame wins over --all-frames
        snap_res = cdp_helper.run_snapshot(page, "authFrame", True)
        self.assertIn("snapshot", snap_res)
        self.assertNotIn("frameSnapshots", snap_res)
        self.assertEqual(snap_res["snapshot"]["frame"], "auth")

        # eval: explicit --frame wins over --all-frames
        eval_res = cdp_helper.run_eval(page, "document.title", "authFrame", True)
        self.assertIn("frameUrl", eval_res)
        self.assertNotIn("results", eval_res)
        self.assertEqual(eval_res["frameUrl"], "https://cert.example.kr/sign")

        # all_frames without --frame scans every frame
        all_snap = cdp_helper.run_snapshot(page, None, True)
        self.assertIn("frameSnapshots", all_snap)
        self.assertEqual(len(all_snap["frameSnapshots"]), 2)

    def test_resolve_locator_prefers_visible_iframe_over_hidden_main_and_warns_multi_match(self):
        main_frame = FakeFrame(
            "",
            "https://portal.example.kr/main",
            locators={
                "button.submit": [{"visible": False, "enabled": True, "id": "hidden-main"}],
                "button.dup": [
                    {"visible": True, "enabled": True, "id": "main-1"},
                    {"visible": True, "enabled": True, "id": "main-2"},
                ],
            },
        )
        child_frame = FakeFrame(
            "authFrame",
            "https://cert.example.kr/sign",
            locators={
                "button.submit": [{"visible": True, "enabled": True, "id": "visible-iframe"}],
                "button.dup": [{"visible": True, "enabled": True, "id": "iframe-1"}],
            },
        )
        page = FakePage([main_frame, child_frame])

        # Hidden main-frame button must NOT hijack visible iframe button
        loc, frame_url, count, warn = cdp_helper.resolve_locator(page, "button.submit", None, False, timeout_ms=200)
        self.assertEqual(loc.item["id"], "visible-iframe")
        self.assertEqual(frame_url, "https://cert.example.kr/sign")
        self.assertEqual(count, 1)
        self.assertIsNone(warn)

        # --all-frames counts matches across all frames and emits warning
        loc2, _, count2, warn2 = cdp_helper.resolve_locator(page, "button.dup", None, True, timeout_ms=200)
        self.assertEqual(loc2.item["id"], "main-1")
        self.assertEqual(count2, 3)
        self.assertIsNotNone(warn2)

        # Explicit --frame overrides --all-frames
        loc3, frame_url3, count3, warn3 = cdp_helper.resolve_locator(page, "button.dup", "authFrame", True, timeout_ms=200)
        self.assertEqual(loc3.item["id"], "iframe-1")
        self.assertEqual(frame_url3, "https://cert.example.kr/sign")
        self.assertEqual(count3, 1)
        self.assertIsNone(warn3)

    def test_snapshot_js_never_reads_password_value_in_main_or_iframe_and_resolves_labels_and_states(self):
        node_exe = shutil.which("node")
        if not node_exe:
            self.skipTest("Node.js not available for executing SNAPSHOT_FRAME_JS harness")

        harness = r"""
const snapFn = %SNAP_JS%;

function makeElement(opts) {
    const attrs = Object.assign({}, opts.attrs || {});
    const el = {
        tagName: (opts.tag || 'input').toUpperCase(),
        id: opts.id || '',
        type: opts.type || '',
        placeholder: opts.placeholder || '',
        title: opts.title || '',
        innerText: opts.innerText || '',
        textContent: opts.textContent || opts.innerText || '',
        disabled: Boolean(opts.disabled),
        checked: Boolean(opts.checked),
        labels: opts.labels || [],
        getAttribute(name) { return Object.prototype.hasOwnProperty.call(attrs, name) ? attrs[name] : null; },
        getBoundingClientRect() { return opts.rect || { width: 100, height: 30 }; },
        closest() { return opts.closestLabel || null; }
    };
    if (opts.trapValue) {
        Object.defineProperty(el, 'value', {
            get() { throw new Error('FORBIDDEN_PASSWORD_VALUE_READ:' + el.id); }
        });
    } else {
        el.value = opts.value || '';
    }
    return el;
}

function runDocTest(docName, nodes, labelsById, labelsFor) {
    globalThis.window = { getComputedStyle: () => ({ display: 'block', visibility: 'visible' }) };
    globalThis.location = { href: 'https://bank.example.kr/' + docName };
    globalThis.document = {
        title: docName + ' 로그인',
        body: { innerText: docName + ' 본문 텍스트' },
        getElementById(id) { return labelsById[id] || null; },
        querySelectorAll(sel) {
            if (sel === 'label[for]') return labelsFor;
            return nodes;
        }
    };
    return snapFn();
}

const pwLabel = {
    getAttribute(n) { return n === 'for' ? 'user_pw' : null; },
    innerText: '비밀번호',
    textContent: '비밀번호'
};
const otpSpan = { innerText: '공동인증서 OTP', textContent: '공동인증서 OTP' };

const buildFields = () => {
    const base = [
        // 1. Password input with <label for> and NO aria-label; reading .value throws!
        makeElement({ tag: 'input', id: 'user_pw', type: 'password', attrs: { type: 'password', name: 'pw' }, trapValue: true }),
        // 2. OTP input with autocomplete="one-time-code" and aria-labelledby; reading .value throws!
        makeElement({ tag: 'input', id: 'otp_box', type: 'text', attrs: { type: 'text', autocomplete: 'one-time-code', 'aria-labelledby': 'otp_lbl', 'aria-invalid': 'true' }, trapValue: true }),
        // 3. Password input falling back to placeholder only; reading .value throws!
        makeElement({ tag: 'input', id: 'pw_ph', type: 'password', placeholder: '2차 암호 입력', attrs: { type: 'password', placeholder: '2차 암호 입력' }, trapValue: true }),
        // 4. Normal checkbox + ARIA states
        makeElement({ tag: 'input', id: 'save_id', type: 'checkbox', checked: true, attrs: { type: 'checkbox', 'aria-label': '아이디 저장' } }),
        // 5. Disabled expandable tab with aria-selected
        makeElement({ tag: 'button', id: 'tab_btn', innerText: '인증서 선택', disabled: true, attrs: { role: 'tab', 'aria-selected': 'true', 'aria-expanded': 'false' } })
    ];
    // Add 150 extra buttons to verify truncation reporting (total 155 -> 150 kept, truncatedCount=5)
    for (let i = 0; i < 150; i++) {
        base.push(makeElement({ tag: 'button', id: 'extra_' + i, innerText: '항목 ' + i }));
    }
    return base;
};

const mainSnap = runDocTest('main', buildFields(), { otp_lbl: otpSpan }, [pwLabel]);
const iframeSnap = runDocTest('iframe_cert', buildFields(), { otp_lbl: otpSpan }, [pwLabel]);
console.log(JSON.stringify({ mainSnap, iframeSnap }));
""".replace("%SNAP_JS%", cdp_helper.SNAPSHOT_FRAME_JS)

        proc = subprocess.run([node_exe, "-e", harness], capture_output=True, text=True, encoding="utf-8", timeout=10)
        self.assertEqual(proc.returncode, 0, msg=f"Node harness failed: {proc.stderr}")
        res = json.loads(proc.stdout)

        for key in ("mainSnap", "iframeSnap"):
            snap = res[key]
            items = snap["interactive"]
            self.assertEqual(len(items), 150)
            self.assertEqual(snap["totalInteractive"], 155)
            self.assertTrue(snap["truncated"])
            self.assertEqual(snap["truncatedCount"], 5)

            pw = items[0]
            self.assertEqual(pw["label"], "비밀번호")
            self.assertTrue(pw["isPassword"])
            self.assertEqual(pw["value"], "[REDACTED]")

            otp = items[1]
            self.assertEqual(otp["label"], "공동인증서 OTP")
            self.assertTrue(otp["isPassword"])
            self.assertEqual(otp["value"], "[REDACTED]")
            self.assertIs(otp["ariaInvalid"], True)

            pw_ph = items[2]
            self.assertEqual(pw_ph["label"], "2차 암호 입력")
            self.assertTrue(pw_ph["isPassword"])
            self.assertEqual(pw_ph["value"], "[REDACTED]")

            chk = items[3]
            self.assertIs(chk["checked"], True)
            self.assertIs(chk["disabled"], False)

            tab = items[4]
            self.assertEqual(tab["role"], "tab")
            self.assertIs(tab["disabled"], True)
            self.assertIs(tab["selected"], True)
            self.assertIs(tab["expanded"], False)


class ServerShimTests(unittest.TestCase):
    def test_resolve_forward_args_defaults_to_mcp(self):
        self.assertEqual(server_shim.resolve_forward_args([]), ["--mcp"])
        self.assertEqual(server_shim.resolve_forward_args(["self-test"]), ["self-test"])
        self.assertEqual(server_shim.resolve_forward_args(["--mcp"]), ["--mcp"])

    def test_build_child_env_prefers_program_files_dotnet_over_user_dotnet(self):
        with tempfile.TemporaryDirectory() as tmp:
            pf = os.path.join(tmp, "ProgramFiles")
            sys_dotnet = os.path.join(pf, "dotnet")
            os.makedirs(os.path.join(sys_dotnet, "host", "fxr", "10.0.7"))
            os.makedirs(os.path.join(sys_dotnet, "shared", "Microsoft.NETCore.App", "10.0.7"))

            fake_home = os.path.join(tmp, "Home")
            user_dotnet = os.path.join(fake_home, ".dotnet")
            os.makedirs(os.path.join(user_dotnet, "host", "fxr", "10.0.0"))
            os.makedirs(os.path.join(user_dotnet, "shared", "Microsoft.NETCore.App", "10.0.0"))

            env = server_shim.build_child_env({"ProgramFiles": pf, "USERPROFILE": fake_home})
            self.assertEqual(os.path.normcase(env["DOTNET_ROOT"]), os.path.normcase(sys_dotnet))

            # Fallback to user ~/.dotnet when Program Files has no .NET 10 runtime
            empty_pf = os.path.join(tmp, "EmptyPF")
            os.makedirs(empty_pf)
            env_fallback = server_shim.build_child_env({"ProgramFiles": empty_pf, "USERPROFILE": fake_home})
            self.assertEqual(os.path.normcase(env_fallback["DOTNET_ROOT"]), os.path.normcase(user_dotnet))

            # Respect explicit DOTNET_ROOT override
            env_explicit = server_shim.build_child_env({"DOTNET_ROOT": "D:\\custom\\dotnet", "ProgramFiles": pf, "USERPROFILE": fake_home})
            self.assertEqual(env_explicit["DOTNET_ROOT"], "D:\\custom\\dotnet")

    def test_job_object_terminates_child_when_parent_killed(self):
        if os.name != "nt":
            self.skipTest("Windows Job Object test only runs on Windows")

        with tempfile.TemporaryDirectory() as tmp:
            pid_file = os.path.join(tmp, "grandchild.pid")
            parent_script = (
                "import sys\n"
                "sys.path.insert(0, sys.argv[1])\n"
                "import server\n"
                "child_code = 'import os, sys, time; open(sys.argv[1], \"w\").write(str(os.getpid())); time.sleep(60)'\n"
                "server.run_with_job([sys.executable, '-c', child_code, sys.argv[2]])\n"
            )
            parent = subprocess.Popen([sys.executable, "-c", parent_script, REPO_ROOT, pid_file])
            try:
                deadline = time.monotonic() + 8.0
                grandchild_pid = None
                while time.monotonic() < deadline:
                    if os.path.exists(pid_file):
                        with open(pid_file, "r", encoding="utf-8") as pf:
                            raw = pf.read().strip()
                        if raw.isdigit():
                            grandchild_pid = int(raw)
                            break
                    time.sleep(0.05)

                self.assertIsNotNone(grandchild_pid, "Grandchild did not start in time")
                # Force-kill parent (simulating abrupt MCP host shutdown)
                parent.kill()
                parent.wait(timeout=5)

                # Verify grandchild process exited immediately via JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                import ctypes
                kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
                SYNCHRONIZE = 0x00100000
                WAIT_OBJECT_0 = 0x00000000
                h = kernel32.OpenProcess(SYNCHRONIZE, False, grandchild_pid)
                if h:
                    try:
                        wait_res = kernel32.WaitForSingleObject(h, 3000)
                        self.assertEqual(wait_res, WAIT_OBJECT_0, f"Grandchild PID {grandchild_pid} survived parent kill!")
                    finally:
                        kernel32.CloseHandle(h)
            finally:
                if parent.poll() is None:
                    parent.kill()
                    parent.wait(timeout=5)

    def test_validate_launch_url_and_screenshot_out_path(self):
        self.assertEqual(cdp_helper.validate_launch_url("https://example.com/login"), "https://example.com/login")
        self.assertEqual(cdp_helper.validate_launch_url("about:blank"), "about:blank")
        for bad_url in (
            "file:///C:/Windows/win.ini",
            "--load-extension=C:\\evil",
            "javascript:alert(1)",
            "https://example.com\n--evil",
        ):
            with self.assertRaises(ValueError):
                cdp_helper.validate_launch_url(bad_url)

        with tempfile.TemporaryDirectory() as tmp:
            ok_png = os.path.join(tmp, "shot.png")
            self.assertEqual(cdp_helper.validate_screenshot_out_path(ok_png), os.path.abspath(ok_png))
            for bad_out in (
                r"\\server\share\shot.png",
                "//server/share/shot.png",
                r"\/server/share/shot.png",
                r"/\server\share\shot.png",
                os.path.join(tmp, "shot.png:secret"),
                os.path.join(tmp, "CON.png"),
                os.path.join(tmp, "NUL.jpg"),
                os.path.join(tmp, "COM1.jpeg"),
                os.path.join(tmp, "evil.exe"),
                tmp,
            ):
                with self.assertRaises(ValueError, msg=f"Expected rejection for {bad_out}"):
                    cdp_helper.validate_screenshot_out_path(bad_out)

    def test_snapshot_js_redacts_webkit_text_security_and_contenteditable_pin(self):
        node_exe = shutil.which("node")
        if not node_exe:
            self.skipTest("Node.js not available")

        harness = r"""
const snapFn = %SNAP_JS%;
const cssPw = {
    tagName: 'INPUT',
    id: 'pw_css',
    type: 'text',
    placeholder: '',
    title: '',
    innerText: '',
    textContent: '',
    disabled: false,
    labels: [],
    _style: { display: 'block', visibility: 'visible', webkitTextSecurity: 'disc', getPropertyValue: (k) => k === '-webkit-text-security' ? 'disc' : '' },
    getAttribute(n) { return n === 'type' ? 'text' : null; },
    getBoundingClientRect() { return { width: 100, height: 30 }; },
    closest() { return null; },
};
Object.defineProperty(cssPw, 'value', { get() { throw new Error('LEAKED_CSS_PW'); } });

const cePin = {
    tagName: 'DIV',
    id: 'pin_box',
    type: '',
    placeholder: '',
    title: 'PIN 입력',
    innerText: '987654',
    textContent: '987654',
    disabled: false,
    isContentEditable: true,
    labels: [],
    _style: { display: 'block', visibility: 'visible', webkitTextSecurity: 'none', getPropertyValue: () => '' },
    getAttribute(n) { return ({ contenteditable: 'true', role: 'textbox', 'aria-label': '비밀번호' })[n] || null; },
    getBoundingClientRect() { return { width: 100, height: 30 }; },
    closest() { return null; },
};

globalThis.window = { getComputedStyle: (el) => el._style };
globalThis.location = { href: 'https://bank.example.kr/pin' };
globalThis.document = {
    title: 'PIN',
    body: { innerText: 'PIN 입력 화면\n987654\n확인' },
    getElementById() { return null; },
    querySelectorAll(sel) { return sel === 'label[for]' ? [] : [cssPw, cePin]; }
};
console.log(JSON.stringify(snapFn()));
""".replace("%SNAP_JS%", cdp_helper.SNAPSHOT_FRAME_JS)

        proc = subprocess.run([node_exe, "-e", harness], capture_output=True, text=True, encoding="utf-8", check=True)
        data = json.loads(proc.stdout)
        by_id = {e["id"]: e for e in data["interactive"]}
        self.assertTrue(by_id["pw_css"]["isPassword"])
        self.assertEqual(by_id["pw_css"]["value"], "[REDACTED]")
        self.assertTrue(by_id["pin_box"]["isPassword"])
        self.assertEqual(by_id["pin_box"]["value"], "[REDACTED]")
        self.assertNotIn("987654", by_id["pin_box"]["label"])
        self.assertNotIn("987654", data["text"])
        self.assertIn("[REDACTED]", data["text"])

    def test_fetch_cdp_json_uses_no_proxy_opener_and_blocks_redirects(self):
        from unittest.mock import patch, MagicMock
        import urllib.error

        fake_resp = MagicMock()
        fake_resp.read.return_value = b'[{"type":"page","url":"https://a.test"}]'
        fake_resp.__enter__.return_value = fake_resp
        fake_resp.__exit__.return_value = False

        with patch.object(cdp_helper._NO_PROXY_OPENER, "open", return_value=fake_resp) as mock_open:
            res = cdp_helper.fetch_cdp_json("http://127.0.0.1:9222/json/list", timeout_s=2.0)
            self.assertEqual(len(res), 1)
            mock_open.assert_called_once_with("http://127.0.0.1:9222/json/list", timeout=2.0)

        handler = cdp_helper._NoRedirectHandler()
        req = urllib.request.Request("http://127.0.0.1:9222/json/list")
        with self.assertRaises(urllib.error.HTTPError):
            handler.redirect_request(req, None, 302, "Found", {}, "http://evil.example/")

    def test_inspect_frame_matches_treats_is_enabled_exception_as_false(self):
        class ThrowingEnabledLocator:
            def is_visible(self, timeout=500):
                return True
            def is_enabled(self, timeout=500):
                raise RuntimeError("detached")

        class FakeLocGroup:
            def count(self):
                return 1
            def nth(self, idx):
                return ThrowingEnabledLocator()

        class FakeFrameObj:
            def locator(self, sel):
                return FakeLocGroup()

        vis_en, vis_any = cdp_helper._inspect_frame_matches(FakeFrameObj(), "button")
        self.assertEqual(len(vis_any), 1)
        self.assertEqual(len(vis_en), 0)


if __name__ == "__main__":
    unittest.main()
