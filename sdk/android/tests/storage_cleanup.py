"""Run after publishing the AAR: python tests/storage_cleanup.py <serial> [case].

Cases are offer, cancel, permission, corrupt, resume, active, success, failure, or all.
Requires Python 3, OpenSSL, adb and an unlocked API 33+ test device without
dev.distributish.sample installed.
"""

import re
import sys

from rotation import Device, PACKAGE, run_with_fixture


UPDATE_DIRECTORY = "files/distributish-updates"
WITHDRAWN_PARTIAL = UPDATE_DIRECTORY + "/999-" + "a" * 64 + ".apk.part"
SUPERSEDED_PARTIAL = UPDATE_DIRECTORY + "/101-" + "b" * 64 + ".apk.part"


def updater_partial(build, digest):
    return f"{UPDATE_DIRECTORY}/{build}-{digest}.apk.part"


def installer_button(device, labels):
    return device.wait_for(
        f"Android installer button {labels}",
        lambda: next(
            (node for node in device.screen().iter("node")
             if "packageinstaller" in node.get("package", "").lower()
             and node.get("class") == "android.widget.Button"
             and node.get("text", "").casefold() in labels),
            None,
        ),
    )


def accept_offer(device):
    device.adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
    button = device.wait_for(
        "the sample update offer",
        lambda: device.screen().find(
            f".//node[@package='{PACKAGE}'][@resource-id='android:id/button1']"
        ),
    )
    device.tap(button)
    return button.get("text")


def exercise_install_retry(device, server, case, current_partial):
    adb = device.adb
    server.finish_transfer.set()
    before = server.request_counts["/apk"]
    if case != "permission":
        adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
    initial = accept_offer(device)
    if initial.casefold() != "download update":
        raise AssertionError(f"Fresh install prompted with {initial!r}")
    if case != "permission":
        device.tap(installer_button(device, ("cancel", "取消")))
    else:
        device.wait_for("install source settings", lambda: device.screen().find(
            ".//node[@package='com.android.settings']"
        ))
        adb("shell", "input", "keyevent", "KEYCODE_BACK")
    device.wait_for("return to sample after cancellation", lambda: device.screen().find(
        f".//node[@resource-id='{PACKAGE}:id/check']"
    ))
    adb("shell", "am", "force-stop", PACKAGE)
    cached = current_partial.removesuffix(".part")
    if not device.file_exists(cached):
        raise AssertionError(f"{case} discarded the completed APK")
    if case == "corrupt":
        # Keep the size and name intact so only a digest check can detect the change.
        adb("shell", "run-as", PACKAGE, "dd", "if=/dev/zero", f"of={cached}",
            "bs=1", "count=1", "conv=notrunc")
    adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
    retry = accept_offer(device)
    confirm = installer_button(device, ("update", "install", "更新", "安装"))
    requests = server.request_counts["/apk"] - before
    expected = (2, "download update") if case == "corrupt" else (1, "install update")
    if (requests, retry.casefold()) != expected:
        raise AssertionError(f"{case} retry made {requests} total APK requests with prompt {retry!r}")
    if adb("shell", "run-as", PACKAGE, "sha256sum", cached).split()[0] != server.published_apk_sha256:
        raise AssertionError("Installation did not use the signed APK")
    device.tap(confirm)
    device.wait_for("build 101 to be installed", lambda:
                    re.search(r"\bversionCode=101\b", adb("shell", "dumpsys", "package", PACKAGE)))
    server.respond_no_update()
    adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
    device.wait_for("cleanup after upgrade", lambda: not device.file_exists(cached))
    print(f"PASS: {case}, restart, confirmation and upgrade used {requests} APK GET(s) and reclaimed the APK.")


def exercise_resume(device, server, current_partial):
    adb = device.adb
    server.transfer_started.clear()
    server.finish_transfer.clear()
    before = len(server.apk_ranges)
    adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
    accept_offer(device)
    if not server.transfer_started.wait(10):
        raise AssertionError("The first transfer never started")

    def partial_length():
        if not device.file_exists(current_partial):
            return 0
        return int(adb("shell", "run-as", PACKAGE, "stat", "-c", "%s", current_partial))

    device.wait_for("a nonempty partial download", lambda: partial_length() > 0)
    adb("shell", "am", "force-stop", PACKAGE)
    offset = partial_length()
    server.finish_transfer.set()
    retry = accept_offer(device)
    installer_button(device, ("update", "install", "更新", "安装"))
    if server.apk_ranges[before:] != [None, f"bytes={offset}-"]:
        raise AssertionError(f"Expected resume from {offset}, got {server.apk_ranges[before:]}")
    if retry.casefold() != "resume download":
        raise AssertionError(f"Partial APK prompted with {retry!r}")
    print(f"PASS: after process death the SDK requested only bytes {offset} onward.")


def exercise_active_download(device, server, current_partial):
    adb = device.adb
    server.transfer_started.clear()
    server.finish_transfer.clear()
    accept_offer(device)
    if not server.transfer_started.wait(10):
        raise AssertionError("The active-download fixture did not receive an APK request")

    def partial_digest():
        if not device.file_exists(current_partial):
            return None
        output = adb("shell", "run-as", PACKAGE, "sha256sum", current_partial)
        return output if int(adb(
            "shell", "run-as", PACKAGE, "stat", "-c", "%s", current_partial
        )) > 0 else None

    before = device.wait_for("nonempty bytes in the real active partial", partial_digest)
    adb("shell", "run-as", PACKAGE, "dd", "if=/dev/zero", f"of={WITHDRAWN_PARTIAL}",
        "bs=4096", "count=1")
    server.respond_no_update()

    # NEW_TASK | MULTIPLE_TASK creates a second host and triggers its automatic check.
    adb("shell", "am", "start", "-W", "-f", "0x18000000", "-n", PACKAGE + "/.MainActivity")
    device.wait_for(
        "the overlapping successful check to reclaim the withdrawn marker",
        lambda: not device.file_exists(WITHDRAWN_PARTIAL),
    )
    if partial_digest() != before:
        raise AssertionError(f"Overlapping discovery changed {current_partial}")

    adb("shell", "appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
    server.finish_transfer.set()

    installer_button(device, ("update", "install", "更新", "安装"))
    print("PASS: overlapping discovery reclaimed stale bytes and preserved the active transfer.")


def exercise(serial, server, base_apk, case):
    device = Device(serial)
    adb = device.adb
    if int(adb("shell", "getprop", "ro.build.version.sdk")) < 33:
        raise RuntimeError("The storage-cleanup test requires API 33 or newer")
    if adb("shell", "pm", "path", PACKAGE, check=False):
        raise RuntimeError(f"Use a disposable test device without {PACKAGE} installed")

    current_partial = updater_partial(101, server.published_apk_sha256)
    reverse_port = f"tcp:{server.server_port}"
    adb("reverse", "--no-rebind", reverse_port, reverse_port)
    installed = False
    try:
        adb("install", str(base_apk))
        installed = True
        adb("shell", "cmd", "locale", "set-app-locales", PACKAGE, "--locales", "en-US")
        adb("shell", "run-as", PACKAGE, "mkdir", "-p", UPDATE_DIRECTORY)
        if case in ("cancel", "permission", "corrupt"):
            exercise_install_retry(device, server, case, current_partial)
            return
        if case == "resume":
            exercise_resume(device, server, current_partial)
            return
        if case == "active":
            exercise_active_download(device, server, current_partial)
            return
        withdrawn = [WITHDRAWN_PARTIAL, WITHDRAWN_PARTIAL.removesuffix(".part")]
        superseded = [SUPERSEDED_PARTIAL, SUPERSEDED_PARTIAL.removesuffix(".part")]
        paths = list(withdrawn)
        if case == "offer":
            paths.extend((current_partial, *superseded))
        for path in paths:
            adb("shell", "run-as", PACKAGE, "dd", "if=/dev/zero", f"of={path}", "bs=4096", "count=1")
        preserved = current_partial if case == "offer" else WITHDRAWN_PARTIAL
        before = adb("shell", "run-as", PACKAGE, "sha256sum", preserved)

        if case == "success":
            server.respond_no_update()
            expected_title = "App is up to date"
        elif case == "failure":
            server.respond_with_discovery_failure()
            expected_title = "Couldn’t check for updates"
        else:
            expected_title = "Update available"

        adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
        if case != "offer":
            check_button = device.wait_for(
                "the sample check button",
                lambda: device.screen().find(
                    ".//node[@resource-id='dev.distributish.sample:id/check']"
                ),
            )
            device.tap(check_button)
        device.wait_for(
            f"the discovery result titled {expected_title!r}",
            lambda: next(
                (node for node in device.screen().iter("node")
                 if node.get("text") == expected_title),
                None,
            ),
        )

        expected_withdrawn = case == "failure"
        for path in withdrawn:
            if device.file_exists(path) != expected_withdrawn:
                action = "preserve" if expected_withdrawn else "reclaim"
                raise AssertionError(f"Discovery did not {action} {path}")
        if case != "success" and adb("shell", "run-as", PACKAGE, "sha256sum", preserved) != before:
            raise AssertionError(f"Discovery changed the resumable bytes in {preserved}")
        if case == "offer" and any(device.file_exists(path) for path in superseded):
            raise AssertionError("Signed offer discovery preserved superseded bytes")

        if case == "offer":
            print("PASS: signed offer retained its partial and reclaimed a superseded partial.")
        elif case == "success":
            print("PASS: successful no_update discovery reclaimed the withdrawn partial.")
        else:
            print("PASS: failed discovery preserved the resumable partial.")
    finally:
        server.finish_transfer.set()
        if installed:
            adb("uninstall", PACKAGE, check=False)
        adb("reverse", "--remove", reverse_port, check=False)


CASES = ("offer", "cancel", "permission", "corrupt", "resume", "active", "success", "failure")


def exercise_cases(serial, server, base_apk, case):
    published = server.responses
    for selected in CASES if case == "all" else (case,):
        server.responses = published
        server.response_statuses = {}
        exercise(serial, server, base_apk, selected)


def main(serial, case):
    run_with_fixture(
        serial,
        lambda actual_serial, server, base_apk:
        exercise_cases(actual_serial, server, base_apk, case),
    )


if __name__ == "__main__":
    valid_cases = (*CASES, "all")
    if (len(sys.argv) not in (2, 3)
            or len(sys.argv) == 3 and sys.argv[2] not in valid_cases):
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2] if len(sys.argv) == 3 else "all")
