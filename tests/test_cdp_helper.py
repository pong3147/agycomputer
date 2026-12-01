import io
import json
import os
import subprocess
import sys
import unittest
from contextlib import redirect_stderr

REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
sys.path.insert(0, SCRIPTS_DIR)

import cdp_helper  # noqa: E402


class FakeFrame:
    def __init__(self, name, url):
        self.name = name
        self.url = url


class FakePage:
    def __init__(self, frames):
        self.frames = frames
        self.main_frame = frames[0] if frames else None


class CdpHelperTests(unittest.TestCase):
    def test_no_utf8_bom_on_python_files(self):
        for rel in ("server.py", os.path.join("scripts", "cdp_helper.py")):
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

    def test_pick_frame_and_list_frames_summary(self):
        f0 = FakeFrame("", "https://portal.example.kr/main")
        f1 = FakeFrame("authFrame", "https://cert.example.kr/sign")
        f2 = FakeFrame("subFrame", "https://portal.example.kr/notice")
        page = FakePage([f0, f1, f2])

        summary = cdp_helper.list_frames_summary(page)
        self.assertEqual(len(summary), 3)
        self.assertTrue(summary[0]["isMain"])
        self.assertFalse(summary[1]["isMain"])

        self.assertIs(cdp_helper.pick_frame(page, None), f0)
        self.assertIs(cdp_helper.pick_frame(page, "1"), f1)
        self.assertIs(cdp_helper.pick_frame(page, "authFrame"), f1)
        self.assertIs(cdp_helper.pick_frame(page, "notice"), f2)

        with self.assertRaises(RuntimeError):
            cdp_helper.pick_frame(page, "99")
        with self.assertRaises(RuntimeError):
            cdp_helper.pick_frame(page, "nonexistent")

    def test_tabs_unreachable_endpoint_returns_clean_json_error(self):
        proc = subprocess.run(
            [sys.executable, os.path.join(SCRIPTS_DIR, "cdp_helper.py"), "tabs", "--endpoint", "http://127.0.0.1:59999"],
            capture_output=True,
            text=True,
            timeout=10,
        )
        self.assertNotEqual(proc.returncode, 0)
        err = json.loads(proc.stderr.strip())
        self.assertEqual(err["status"], "error")
        self.assertIn("remote-debugging-port", err["message"])


if __name__ == "__main__":
    unittest.main()
