"""Run after publishing the AAR: python tests/storage_cleanup.py <serial> [case].

Cases are offer, active, success, failure, or all. Requires Python 3, OpenSSL, adb and an
unlocked API 33+ test device without dev.distributish.sample installed.
"""

import sys

from rotation import Device, PACKAGE, run_with_fixture


UPDATE_DIRECTORY = "files/distributish-updates"
WITHDRAWN_PARTIAL = UPDATE_DIRECTORY + "/999-" + "a" * 64 + ".apk.part"
SUPERSEDED_PARTIAL = UPDATE_DIRECTORY + "/101-" + "b" * 64 + ".apk.part"


def updater_partial(build, digest):
    return f"{UPDATE_DIRECTORY}/{build}-{digest}.apk.part"


def exercise_active_download(device, server, current_partial):
    adb = device.adb
    server.transfer_started.clear()
    server.finish_transfer.clear()
    adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity")
    download = device.wait_for(
        "the signed update offer",
        lambda: next(
            (node for node in device.screen().iter("node")
             if node.get("text", "").casefold() == "download update"),
            None,
        ),
    )
    device.tap(download)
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

    def install_confirmation():
        for node in device.screen().iter("node"):
            if ("packageinstaller" in node.get("package", "").lower()
                    and node.get("class") == "android.widget.Button"
                    and node.get("text", "").casefold() in ("update", "install", "更新", "安装")):
                return node
        return None

    device.wait_for("installation confirmation after the preserved transfer", install_confirmation)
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
        if case == "active":
            exercise_active_download(device, server, current_partial)
            return
        paths = [WITHDRAWN_PARTIAL]
        if case == "offer":
            paths.extend((current_partial, SUPERSEDED_PARTIAL))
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
        if device.file_exists(WITHDRAWN_PARTIAL) != expected_withdrawn:
            action = "preserve" if expected_withdrawn else "reclaim"
            raise AssertionError(f"Discovery did not {action} {WITHDRAWN_PARTIAL}")
        if case != "success" and adb("shell", "run-as", PACKAGE, "sha256sum", preserved) != before:
            raise AssertionError(f"Discovery changed the resumable bytes in {preserved}")
        if case == "offer" and device.file_exists(SUPERSEDED_PARTIAL):
            raise AssertionError(f"Signed offer discovery preserved {SUPERSEDED_PARTIAL}")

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


def exercise_cases(serial, server, base_apk, case):
    cases = ("offer", "active", "success", "failure") if case == "all" else (case,)
    for selected in cases:
        exercise(serial, server, base_apk, selected)


def main(serial, case):
    run_with_fixture(
        serial,
        lambda actual_serial, server, base_apk:
        exercise_cases(actual_serial, server, base_apk, case),
    )


if __name__ == "__main__":
    valid_cases = ("offer", "active", "success", "failure", "all")
    if (len(sys.argv) not in (2, 3)
            or len(sys.argv) == 3 and sys.argv[2] not in valid_cases):
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2] if len(sys.argv) == 3 else "all")
