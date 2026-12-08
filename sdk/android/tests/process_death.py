"""Run from sdk/android after publishing the AAR: python tests/process_death.py <adb serial>.

Requires Python 3, OpenSSL, adb, jdb and an unlocked API 33+ test device. The
test installs and removes only the SDK sample package. It refuses to overwrite
an existing installation.
"""

import queue
import re
import shutil
import subprocess
import sys
import threading
import time
import xml.etree.ElementTree as ET
from rotation import PACKAGE, run_with_fixture

INSTALL_PREFERENCES = "shared_prefs/dev.distributish.updater.install.xml"


class Jdb:
    def __init__(self, port):
        executable = shutil.which("jdb")
        if executable is None:
            raise RuntimeError("jdb was not found on PATH")
        self.output = queue.Queue()
        self.transcript = []
        self.process = subprocess.Popen(
            [
                executable,
                "-connect",
                f"com.sun.jdi.SocketAttach:hostname=localhost,port={port}",
            ], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, bufsize=0,
        )
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        while True:
            character = self.process.stdout.read(1)
            if not character:
                return
            self.output.put(character)

    def command(self, value):
        self.process.stdin.write(value + "\n")
        self.process.stdin.flush()

    def wait_for(self, description, patterns, seconds=20):
        deadline = time.monotonic() + seconds
        collected = ""
        while time.monotonic() < deadline:
            try:
                character = self.output.get(timeout=0.25)
            except queue.Empty:
                if self.process.poll() is not None:
                    break
                continue
            collected += character
            self.transcript.append(character)
            if any(pattern in collected for pattern in patterns):
                return collected
        transcript = "".join(self.transcript)[-4000:]
        raise AssertionError(f"Timed out waiting for {description}. jdb output:\n{transcript}")

    def close(self):
        if self.process.poll() is None:
            try:
                self.command("quit")
                self.process.wait(timeout=5)
            except (BrokenPipeError, subprocess.TimeoutExpired):
                self.process.terminate()
                self.process.wait(timeout=5)


def exercise(serial, server, base_apk, background_at_commit=False):
    def adb(*args, check=True, timeout=40):
        process = subprocess.run(
            ["adb", "-s", serial, *args], capture_output=True, check=False,
            timeout=timeout, encoding="utf-8", errors="replace",
        )
        if check and process.returncode != 0:
            raise RuntimeError(
                f"adb {' '.join(args)} failed ({process.returncode}): "
                f"{process.stdout.strip()} {process.stderr.strip()}"
            )
        return process.stdout.strip()

    def wait_for(description, probe, seconds=25):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            result = probe()
            if result:
                return result
            time.sleep(0.25)
        raise AssertionError(f"Timed out waiting for {description}")

    def screen():
        dump = adb("exec-out", "uiautomator", "dump", "/dev/tty")
        if "</hierarchy>" not in dump:
            return ET.Element("hierarchy")
        end = dump.index("</hierarchy>") + len("</hierarchy>")
        return ET.fromstring(dump[:end])

    def tap(node):
        bounds = list(map(int, re.findall(r"\d+", node.get("bounds"))))
        adb("shell", "input", "tap", str((bounds[0] + bounds[2]) // 2), str((bounds[1] + bounds[3]) // 2))

    def install_state():
        xml = adb("exec-out", "run-as", PACKAGE, "cat", INSTALL_PREFERENCES)
        root = ET.fromstring(xml)
        values = {}
        for child in root:
            values[child.get("name")] = child.text if child.tag == "string" else child.get("value")
        return values

    def confirmation_visible():
        for node in screen().iter("node"):
            if ("packageinstaller" in node.get("package", "").lower()
                    and node.get("class") == "android.widget.Button"
                    and node.get("text", "").casefold() in ("update", "install", "更新", "安装")):
                return True
        return False

    if int(adb("shell", "getprop", "ro.build.version.sdk")) < 33:
        raise RuntimeError("The process-death test requires API 33 or newer")
    if adb("shell", "pm", "path", PACKAGE, check=False):
        raise RuntimeError(f"Use a disposable test device without {PACKAGE} installed")

    reverse_port = f"tcp:{server.server_port}"
    adb("reverse", "--no-rebind", reverse_port, reverse_port)
    installed = False
    debugger = None
    debugger_port = None
    try:
        adb("install", str(base_apk))
        installed = True
        adb("shell", "am", "start", "-D", "-n", PACKAGE + "/.MainActivity")
        pid = wait_for("the debug sample process", lambda: adb("shell", "pidof", PACKAGE, check=False))

        debugger_port = int(adb("forward", "tcp:0", f"jdwp:{pid}"))
        debugger = Jdb(debugger_port)
        debugger.wait_for("the initial debugger prompt", (">", "main[1]"))
        breakpoint = "stop thread in" if background_at_commit else "stop in"
        debugger.command(f"{breakpoint} android.content.pm.PackageInstaller$Session.commit")
        debugger.wait_for("the PackageInstaller commit breakpoint", (">",))
        debugger.command("cont")

        wait_for(
            "the update offer",
            lambda: screen().find(".//node[@resource-id='android:id/button1']") is not None,
            seconds=45,
        )
        offer = screen().find(".//node[@resource-id='android:id/button1']")
        if offer is None:
            raise AssertionError("The update offer disappeared before it could be selected")
        tap(offer)
        if not server.transfer_started.wait(10):
            raise AssertionError("The sample did not start the APK download")
        adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
        server.finish_transfer.set()
        debugger.wait_for(
            "PackageInstaller.Session.commit",
            ("PackageInstaller$Session.commit()",),
            seconds=40,
        )

        before = install_state()
        session_id = int(before.get("session_id", "-1"))
        if session_id < 0 or before.get("commit_attempted") != "true":
            raise AssertionError(f"Commit state was not durable at the boundary: {before}")

        if background_at_commit:
            debugger.wait_for("the thread-only breakpoint prompt", ("> ",))
            adb("shell", "input", "keyevent", "KEYCODE_HOME")
            focused = wait_for(
                "the launcher to become foreground",
                lambda: foreground_package(adb) if foreground_package(adb) != PACKAGE else None,
            )
            debugger.command("resume")
            try:
                wait_for(
                    "the background confirmation callback",
                    lambda: install_state().get("confirmation_session") == str(session_id),
                    seconds=40,
                )
            except AssertionError as failure:
                transcript = "".join(debugger.transcript)[-2000:]
                raise AssertionError(
                    f"{failure}; state={install_state()!r}; focus={foreground_package(adb)!r}; "
                    f"jdb={transcript!r}"
                ) from failure
            if foreground_package(adb) != focused:
                raise AssertionError("The confirmation callback changed the foreground app")
            adb("shell", "run-as", PACKAGE, "kill", "-9", pid)
        else:
            adb("shell", "am", "force-stop", PACKAGE)
        wait_for("the sample process to stop", lambda: not adb("shell", "pidof", PACKAGE, check=False))
        debugger.close()
        debugger = None
        adb("forward", "--remove", f"tcp:{debugger_port}")
        debugger_port = None

        adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
        after = install_state()
        recovered_session_id = int(after.get("session_id", "-1"))
        if recovered_session_id != session_id:
            raise AssertionError(
                f"Recovery replaced PackageInstaller session {session_id} with {recovered_session_id}; "
                f"state={after!r}"
            )
        try:
            wait_for("Android install confirmation after process death", confirmation_visible)
        except AssertionError as failure:
            visible = [
                (node.get("package"), node.get("class"), node.get("text"))
                for node in screen().iter("node") if node.get("text")
            ]
            raise AssertionError(
                f"{failure}; state={install_state()!r}; focus={foreground_package(adb)!r}; "
                f"visible={visible!r}"
            ) from failure
        boundary = "background callback and process death" if background_at_commit else "process death at commit"
        print(f"PASS: {boundary} preserved session {session_id}; foreground return displayed confirmation.")
    finally:
        server.finish_transfer.set()
        if debugger is not None:
            debugger.close()
        if debugger_port is not None:
            adb("forward", "--remove", f"tcp:{debugger_port}", check=False)
        if installed:
            adb("uninstall", PACKAGE, check=False)
        adb("reverse", "--remove", reverse_port, check=False)


def foreground_package(adb):
    activities = adb("shell", "dumpsys", "activity", "activities")
    match = re.search(r"topResumedActivity=.*? u[0-9]+ ([A-Za-z0-9_.]+)/", activities)
    return match.group(1) if match else None


def exercise_cases(serial, server, base_apk):
    exercise(serial, server, base_apk)
    server.transfer_started.clear()
    server.finish_transfer.clear()
    exercise(serial, server, base_apk, background_at_commit=True)


def main(serial):
    run_with_fixture(serial, exercise_cases)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    main(sys.argv[1])
