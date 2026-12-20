"""Run from sdk/android after publishing the AAR: python tests/rotation.py <adb serial>.

Requires Python 3, OpenSSL, adb and an unlocked API 33+ test device. Installs and
removes the sample on that device. Refuses to overwrite an existing installation.
"""

import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import xml.etree.ElementTree as ET
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

SDK = Path(__file__).resolve().parents[1]
PACKAGE = "dev.distributish.sample"
TRANSFER_CHUNK_SIZE = 65536


class ReleaseServer(ThreadingHTTPServer):
    def __init__(self):
        super().__init__(("127.0.0.1", 0), ReleaseRequest)
        self.transfer_started = threading.Event()
        self.finish_transfer = threading.Event()
        self.responses = {}
        self.response_statuses = {}
        self.request_counts = Counter()
        self.apk_ranges = []
        self.published_apk_length = 0
        self.published_apk_sha256 = ""

    def publish(self, apk, key):
        self.published_apk_sha256 = hashlib.sha256(apk).hexdigest()
        manifest = json.dumps({
            "schema_version": 1, "kind": "installer", "app_id": "sample-app",
            "channel": "stable", "platform": "android", "architecture": "universal",
            "build": 101, "full": {
                "file_name": "sample.apk", "url": "/apk", "length": len(apk),
                "sha256": self.published_apk_sha256,
            },
        }).encode()
        der = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", key], input=manifest)
        # OpenSSL emits two DER INTEGERs. The wire protocol uses fixed-width r || s.
        r = int.from_bytes(der[4:4 + der[3]], "big")
        s = int.from_bytes(der[6 + der[3]:], "big")
        self.responses = {
            "/api/v1/apps/sample-app/updates": json.dumps({
                "status": "update", "manifest_url": "/manifest", "signature_url": "/signature",
            }).encode(),
            "/manifest": manifest, "/signature": r.to_bytes(32, "big") + s.to_bytes(32, "big"),
            "/apk": apk,
        }
        self.response_statuses = {}
        self.published_apk_length = len(apk)

    def respond_no_update(self):
        self.responses = {
            "/api/v1/apps/sample-app/updates": b'{"status":"no_update"}',
        }
        self.response_statuses = {}

    def respond_with_discovery_failure(self, status=503):
        self.responses = {
            "/api/v1/apps/sample-app/updates": b"temporarily unavailable",
        }
        self.response_statuses = {
            "/api/v1/apps/sample-app/updates": status,
        }

class ReleaseRequest(BaseHTTPRequestHandler):
    def do_GET(self):
        path = urlsplit(self.path).path
        self.server.request_counts[path] += 1
        body = self.server.responses.get(path)
        if body is None:
            self.send_error(404)
            return
        if path == "/apk":
            requested = self.headers.get("Range")
            self.server.apk_ranges.append(requested)
            if requested is not None:
                match = re.fullmatch(r"bytes=(\d+)-", requested)
                if not match or not 0 < int(match[1]) < len(body):
                    self.send_error(416)
                    return
                start = int(match[1])
                self.send_response(206)
                self.send_header("Content-Range", f"bytes {start}-{len(body) - 1}/{len(body)}")
                self.send_header("Content-Length", str(len(body) - start))
                self.end_headers()
                self.wfile.write(body[start:])
                return
        self.send_response(self.server.response_statuses.get(path, 200))
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if path == "/apk":
            # Let the SDK emit its initial 0% callback before making the paused byte count
            # available. This keeps the expected non-zero progress deterministic despite its
            # 250 ms UI update throttle.
            time.sleep(0.3)
            self.wfile.write(body[:TRANSFER_CHUNK_SIZE])
            self.wfile.flush()
            self.server.transfer_started.set()
            if not self.server.finish_transfer.wait(55):
                return
            body = body[TRANSFER_CHUNK_SIZE:]
        try:
            self.wfile.write(body)
        except ConnectionError:
            # The interrupted-download test deliberately stops the client after the first chunk.
            if path != "/apk":
                raise


def build_sample(version, public_key, port):
    wrapper = SDK / ("gradlew.bat" if os.name == "nt" else "gradlew")
    subprocess.run([str(wrapper), ":sample:assembleDebug", f"-PsampleBuild={version}",
                    f"-PsamplePublicKey={public_key}", f"-PsampleBaseUrl=http://127.0.0.1:{port}"],
                   cwd=SDK, check=True)
    return SDK / "sample/build/outputs/apk/debug/sample-debug.apk"


class Device:
    def __init__(self, serial):
        self.serial = serial

    def adb(self, *args, check=True):
        process = subprocess.run(
            ["adb", "-s", self.serial, *args], capture_output=True, check=False,
            timeout=40, encoding="utf-8", errors="replace",
        )
        if check and process.returncode != 0:
            raise RuntimeError(
                f"adb {' '.join(args)} failed ({process.returncode}): "
                f"{process.stdout.strip()} {process.stderr.strip()}"
            )
        return process.stdout.strip()

    def screen(self):
        dump = self.adb("exec-out", "uiautomator", "dump", "/dev/tty")
        return ET.fromstring(dump[:dump.index("</hierarchy>") + len("</hierarchy>")])

    def tap(self, node):
        left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
        self.adb("shell", "input", "tap", str((left + right) // 2), str((top + bottom) // 2))

    def wait_for(self, description, probe, seconds=20):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            result = probe()
            if result is not None and result is not False:
                return result
            time.sleep(0.25)
        raise AssertionError(f"Timed out waiting for {description}")

    def file_exists(self, path):
        process = subprocess.run(
            ["adb", "-s", self.serial, "shell", "run-as", PACKAGE, "test", "-f", path],
            capture_output=True, check=False, timeout=40,
        )
        return process.returncode == 0


def exercise(serial, server, base_apk):
    device = Device(serial)
    adb = device.adb
    screen = device.screen
    tap = device.tap
    wait_for = device.wait_for

    if int(adb("shell", "getprop", "ro.build.version.sdk")) < 33:
        raise RuntimeError("Testing the app locale requires API 33 or newer")
    if adb("shell", "pm", "path", PACKAGE, check=False):
        raise RuntimeError(f"Use a disposable test device without {PACKAGE} installed")
    port = f"tcp:{server.server_port}"
    previous_rotation = adb("shell", "wm", "user-rotation").split()
    saved_angle = adb("shell", "settings", "get", "system", "user_rotation")
    if previous_rotation[:1] not in (["free"], ["lock"]):
        raise RuntimeError(f"Cannot restore rotation setting {previous_rotation!r}")
    adb("reverse", "--no-rebind", port, port)
    installed = False
    try:
        adb("install", str(base_apk))
        installed = True
        adb("shell", "run-as", PACKAGE, "touch", "rotation-test-marker")
        adb("shell", "cmd", "locale", "set-app-locales", PACKAGE, "--locales", "en-US")
        adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
        wait_for("the update offer", lambda: screen().find(".//node[@resource-id='android:id/button1']") is not None)
        offer = screen()
        button = offer.find(".//node[@resource-id='android:id/button1']")
        print("Download button:", button.get("text"), flush=True)
        tap(button)
        if not server.transfer_started.wait(10):
            raise AssertionError("The sample did not start the APK download")
        expected_percent = min(100, TRANSFER_CHUNK_SIZE * 100 // server.published_apk_length)

        def download_progress(exact=None):
            current = screen()
            if not any(node.get("text") == "Downloading update" for node in current.iter("node")):
                return None
            for node in current.iter("node"):
                match = re.fullmatch(r"(\d+)%", node.get("text", ""))
                if match is None:
                    continue
                percent = int(match.group(1))
                if percent <= expected_percent and (exact is None or percent == exact):
                    return node
            return None

        wait_for("the bounded download progress before rotation", download_progress)
        pid = adb("shell", "pidof", PACKAGE)
        orientation = int(offer.get("rotation"))
        adb("shell", "wm", "user-rotation", "lock", str((orientation + 1) % 4))
        wait_for("screen rotation during transfer", lambda: int(screen().get("rotation")) != orientation)
        wait_for(
            f"the restored download dialog at {expected_percent}%",
            lambda: download_progress(exact=expected_percent),
        )
        adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
        server.finish_transfer.set()
        # The original bug leaves MainActivity in the foreground with the APK orphaned on disk.
        def confirm_button():
            for node in screen().iter("node"):
                if ("packageinstaller" in node.get("package", "").lower()
                        and node.get("class") == "android.widget.Button"
                        and node.get("text", "").casefold() in ("update", "install", "更新", "安装")):
                    return node
            return None
        try:
            confirm = wait_for("Android install confirmation after rotation", confirm_button)
        finally:
            logs = adb("logcat", "-d", "--pid", pid, "-s", "WindowManager:E")
            if "WindowLeaked" in logs:
                raise AssertionError("Rotating the download Activity leaked its dialog window")
        expected_requests = {
            "/api/v1/apps/sample-app/updates": 1,
            "/manifest": 1,
            "/signature": 1,
            "/apk": 1,
        }
        actual_requests = {path: server.request_counts[path] for path in expected_requests}
        if actual_requests != expected_requests:
            raise AssertionError(f"Rotation repeated update requests: {actual_requests}")
        assert button.get("text").casefold() == "download update", "The English app used another language"
        tap(confirm)
        wait_for("build 101 to be installed", lambda:
                 re.search(r"\bversionCode=101\b", adb("shell", "dumpsys", "package", PACKAGE)))
        adb("shell", "run-as", PACKAGE, "test", "-f", "rotation-test-marker")
        print(
            f"PASS: rotated at {expected_percent}%, restored the same visible progress, "
            "made one discovery and APK request, upgraded to 101, and retained app data."
        )
    finally:
        server.finish_transfer.set()
        if previous_rotation == ["free"] and saved_angle in ("0", "1", "2", "3"):
            adb("shell", "wm", "user-rotation", "lock", saved_angle)
        adb("shell", "wm", "user-rotation", *previous_rotation)
        if installed:
            adb("uninstall", PACKAGE)
        adb("reverse", "--remove", port)


def run_with_fixture(serial, test):
    with tempfile.TemporaryDirectory() as temp, ReleaseServer() as server:
        directory = Path(temp)
        key = directory / "test-key.pem"
        public_key = directory / "public.pem"
        subprocess.run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt",
                        "ec_paramgen_curve:P-256", "-out", key], check=True)
        subprocess.run(["openssl", "pkey", "-in", key, "-pubout", "-out", public_key], check=True)
        base_apk = directory / "100.apk"
        shutil.copyfile(build_sample(100, public_key, server.server_port), base_apk)
        candidate = build_sample(101, public_key, server.server_port)
        server.publish(candidate.read_bytes(), key)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            test(serial, server, base_apk)
        finally:
            server.shutdown()


def main(serial):
    run_with_fixture(serial, exercise)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    main(sys.argv[1])
