#!/usr/bin/env python3
"""Exercise the shipped script with a disposable command recorder, without root."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
LINK = "LINK 10155 p2p-wlan0-0 192.168.49.1\n"
VIA = "VIA 192.168.49.44\n"


class LeaseTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(prefix="receiver-")
        self.addCleanup(directory.cleanup)
        self.d = Path(directory.name)
        shutil.copy(ROOT / "Module/module.prop", self.d / "module.prop")
        body = (ROOT / "Module/lease.sh").read_text()
        self.assertEqual(body.count("IP=/system/bin/ip"), 1)
        body = body.replace("IP=/system/bin/ip", f"IP={self.d}/ip")
        body = body.replace("PATH=/system/bin:/system/xbin", f"PATH={self.d}:/usr/bin:/bin")
        self.sh = self.d / "lease.sh"
        self.sh.write_text(body)
        (self.d / "id").write_text("#!/bin/sh\necho 0\n")
        (self.d / "cmd").write_text("#!/bin/sh\necho 'package:dev.commshare.receiver uid:10155'\n")
        shutil.copy(ROOT / "Tests/mock_ip.py", self.d / "ip")
        for name in ("id", "cmd", "ip"):
            (self.d / name).chmod(0o700)

    def send(self, text, code=0, fault=""):
        result = subprocess.run(["bash", str(self.sh)], text=True, input=text, capture_output=True,
                                cwd=self.d, env=dict(os.environ, LAB_FAULT=fault), timeout=12)
        self.assertFalse((self.d / "invalid").exists(), "unexpected command or deletion")
        self.assertEqual(result.returncode, code, (result.stdout, result.stderr, fault))
        if (self.d / "state").exists():
            self.assertEqual(json.loads((self.d / "state").read_text()), {})
        if fault and code != 0:
            self.assertIn("ERR ", result.stdout)
        return result.stdout.splitlines()

    def test_transaction(self):
        self.assertEqual(self.send(LINK + "PING\n" + VIA + "PING\nEND\n"), [
            "READY 1", "LINK 11 82:11:22:33:44:55 24", "OK", "ROUTED", "OK", "DONE"])
        trace = (self.d / "commands").read_text()
        self.assertNotIn("flush", trace)
        self.assertNotIn("replace", trace)
        self.assertEqual(trace.count("uidrange 10155-10155"), 2)
        self.assertLess(trace.index("rule del"), trace.index("route del"))

    def test_eof_and_explicit_stop(self):
        self.send(LINK + VIA)  # broken stdin
        self.send(LINK + "END\n")
        self.send("END\n")
        self.assertEqual(self.send(LINK + VIA + VIA, 1)[-1], "ERR order")

    def test_concurrent_session(self):
        with subprocess.Popen(["bash", str(self.sh)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as p:
            p.stdin.write(LINK)
            p.stdin.flush()
            self.assertEqual(p.stdout.readline().strip(), "READY 1")
            self.assertTrue(p.stdout.readline().startswith("LINK "))
            second = subprocess.run(["bash", str(self.sh)], input=LINK, capture_output=True, text=True, timeout=8)
            self.assertEqual(second.returncode, 1)
            self.assertIn("ERR busy", second.stdout)
            p.stdin.write("END\n")
            p.stdin.flush()
            self.assertEqual(p.stdout.readline().strip(), "DONE")
            self.assertEqual(p.wait(timeout=5), 0)
        self.send(LINK + "END\n")

    def test_conflicts_and_partial_failure(self):
        for fault in ("priority", "lookup", "occupied", "named", "link", "rule", "default",
                      "neighbor", "reused", "redacted", "two", "widened", "duplicate", "lost-link", "policy"):
            with self.subTest(fault=fault):
                self.send(LINK + VIA, 1, fault)

    def test_validation(self):
        for invalid in ["VIA 192.168.49.2\n", "PING\n", "LINK 0 wlan0 1.0.0.1\n", "LINK 10156 p2p-wlan0-0 192.168.49.1\n",
                        "LINK 10155 p2p;bad 192.168.49.1\n", "LINK 10155 p2p-wlan0-0 192.168.049.1\n",
                        "LINK 10155 p2p-wlan0-0 192.168.49.9\n", "LINK 10155 p2p-wlan0-0 192.168.49.1 extra\n"]:
            self.send(invalid, 1)
        for ip in ("192.168.49.0", "192.168.49.255", "192.168.49.1", "192.168.10.6", "10.1.2.3", "x", "1.2.3.4;echo"):
            self.assertEqual(self.send(LINK + f"VIA {ip}\n", 1)[-1], "ERR peer")

    def test_disabled(self):
        (self.d / "disable").touch()
        self.assertEqual(self.send(LINK, 1), ["ERR disabled"])

    def test_manager_contract(self):
        # Stand-ins for the documented functions available when both managers
        # source customize.sh. Never change ownership or write /data/adb here.
        install = (ROOT / "Module/customize.sh").read_text().replace("/system/bin/ip", str(self.d / "ip"))
        wrapper = """abort() { echo "$1"; exit 42; }
ui_print() { :; }
set_perm() { echo "$@"; }
"""
        for api, arch, boot, allowed in [(29, "x64", "true", True), (36, "arm64", "true", True),
                                         (28, "arm64", "true", False), (35, "x86", "true", False),
                                         (35, "arm64", "false", False)]:
            env = dict(os.environ, API=str(api), ARCH=arch, BOOTMODE=boot, MODPATH=str(self.d))
            result = subprocess.run(["sh", "-c", wrapper + install], cwd=self.d, env=env, text=True,
                                    capture_output=True, timeout=5)
            self.assertEqual(result.returncode, 0 if allowed else 42)
            if allowed:
                self.assertEqual(result.stdout.splitlines(), [
                    f"{self.d}/lease.sh 0 0 0700", f"{self.d}/action.sh 0 0 0755"])

    def test_timeout_signal_and_disable(self):
        # Reduce only the idle wait in this private copy. Preserve real reads,
        # state ownership, rollback order, terminal signals and the file lock.
        self.sh.write_text(self.sh.read_text().replace("wait_seconds=24", "wait_seconds=2"))
        for action in ("heartbeat", "term", "disable"):
            with self.subTest(action=action), subprocess.Popen(
                    ["bash", str(self.sh)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as p:
                p.stdin.write(LINK + VIA)
                p.stdin.flush()
                self.assertEqual(p.stdout.readline().strip(), "READY 1")
                self.assertTrue(p.stdout.readline().startswith("LINK "))
                self.assertEqual(p.stdout.readline().strip(), "ROUTED")
                if action == "term":
                    p.terminate()
                if action == "disable":
                    (self.d / "disable").touch()
                    p.stdin.write("PING\n")
                    p.stdin.flush()
                    self.assertEqual(p.stdout.readline().strip(), "ERR disabled")
                self.assertEqual(p.wait(timeout=10), 0 if action == "heartbeat" else 1)
                self.assertEqual(p.stdout.read(), "")
                self.assertEqual(json.loads((self.d / "state").read_text()), {})
                self.assertFalse((self.d / "invalid").exists())


if __name__ == "__main__":
    unittest.main(verbosity=2)
