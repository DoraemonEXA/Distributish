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
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

SDK = Path(__file__).resolve().parents[1]
PACKAGE = "dev.distributish.sample"


class ReleaseServer(ThreadingHTTPServer):
    def __init__(self):
        super().__init__(("127.0.0.1", 0), ReleaseRequest)
        self.transfer_started = threading.Event()
        self.finish_transfer = threading.Event()
        self.responses = {}

    def publish(self, apk, key):
        manifest = json.dumps({
            "schema_version": 1, "kind": "installer", "app_id": "sample-app",
            "channel": "stable", "platform": "android", "architecture": "universal",
            "build": 101, "full": {
                "file_name": "sample.apk", "url": "/apk", "length": len(apk),
                "sha256": hashlib.sha256(apk).hexdigest(),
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


class ReleaseRequest(BaseHTTPRequestHandler):
    def do_GET(self):
        path = urlsplit(self.path).path
        body = self.server.responses.get(path)
        if body is None:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if path == "/apk":
            self.wfile.write(body[:65536])
            self.server.transfer_started.set()
            if not self.server.finish_transfer.wait(55):
                return
            body = body[65536:]
        self.wfile.write(body)


def build_sample(version, public_key, port):
    wrapper = SDK / ("gradlew.bat" if os.name == "nt" else "gradlew")
    subprocess.run([str(wrapper), ":sample:assembleDebug", f"-PsampleBuild={version}",
                    f"-PsamplePublicKey={public_key}", f"-PsampleBaseUrl=http://127.0.0.1:{port}"],
                   cwd=SDK, check=True)
    return SDK / "sample/build/outputs/apk/debug/sample-debug.apk"


def exercise(serial, server, base_apk):
    def adb(*args, check=True):
        p = subprocess.run(["adb", "-s", serial, *args], capture_output=True, check=check,
                           timeout=40, encoding="utf-8", errors="replace")
        return p.stdout.strip()

    def screen():
        dump = adb("exec-out", "uiautomator", "dump", "/dev/tty")
        return ET.fromstring(dump[:dump.index("</hierarchy>") + len("</hierarchy>")])

    def tap(node):
        x, y, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
        adb("shell", "input", "tap", str((x + right) // 2), str((y + bottom) // 2))

    def wait_for(description, probe, seconds=20):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            result = probe()
            if result is not None and result is not False:
                return result
            time.sleep(0.25)
        raise AssertionError(f"Timed out waiting for {description}")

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
        adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
        adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
        wait_for("the update offer", lambda: screen().find(".//node[@resource-id='android:id/button1']") is not None)
        offer = screen()
        button = offer.find(".//node[@resource-id='android:id/button1']")
        print("Download button:", button.get("text"), flush=True)
        tap(button)
        if not server.transfer_started.wait(10):
            raise AssertionError("The sample did not start the APK download")
        pid = adb("shell", "pidof", PACKAGE)
        orientation = int(offer.get("rotation"))
        adb("shell", "wm", "user-rotation", "lock", str((orientation + 1) % 4))
        wait_for("screen rotation during transfer", lambda: int(screen().get("rotation")) != orientation)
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
        assert button.get("text").casefold() == "download update", "The English app used another language"
        tap(confirm)
        wait_for("build 101 to be installed", lambda:
                 re.search(r"\bversionCode=101\b", adb("shell", "dumpsys", "package", PACKAGE)))
        adb("shell", "run-as", PACKAGE, "test", "-f", "rotation-test-marker")
        print("PASS: rotated during download, saw the English offer, upgraded to 101, and retained app data.")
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
