"""Verify installer inspection and editable target fields in Edge.

Run against a development/acceptance server with disposable credentials:
  python browser_installer_inspection.py BASE_URL CI_KEY TOTP_SECRET PACKAGE
"""
import argparse
import base64
import hmac
from pathlib import Path
import time

from playwright.sync_api import expect, sync_playwright



def totp(secret):
    step = int(time.time() // 30).to_bytes(8, "big")
    mac = hmac.digest(base64.b32decode(secret), step, "sha1")
    offset = mac[-1] & 15
    code = int.from_bytes(mac[offset:offset + 4], "big") & 0x7fffffff
    return f"{code % 1_000_000:06d}"


def check_installer_inspection(base, ci_key, secret, package):
    with sync_playwright() as playwright:
        api = playwright.request.new_context(base_url=base, extra_http_headers={
            "Authorization": "Bearer " + ci_key,
        })

        def manage(method, path, data=None):
            response = api.fetch("/api/v1/manage" + path, method=method, data=data)
            assert response.ok, f"{method} {path}: {response.status} {response.text()}"
            return response.json()

        app_id = f"inspect-{int(time.time())}"
        manage("POST", "/apps", {"id": app_id, "displayName": "Inspection browser test"})
        draft = manage("POST", "/drafts", {
            "appId": app_id,
            "channelId": "stable",
            "platform": "windows",
            "architecture": "x64",
            "displayVersion": "before-inspection",
            "build": 1,
        })
        path = "/drafts/" + draft["id"]
        browser = playwright.chromium.launch(channel="msedge")
        page = browser.new_page(viewport={"width": 390, "height": 844}, locale="en-US")
        page.set_default_timeout(45000)
        page.goto(base + "/admin" + path)
        page.locator("#code").fill(totp(secret))
        page.get_by_role("button", name="Sign in", exact=True).click()

        picker = page.locator("[data-package-file]")
        expect(picker).to_be_enabled()
        held = []

        def hold_first_chunk(route):
            if route.request.method == "PATCH" and not held:
                held.append(route)
            else:
                route.continue_()

        pattern = "**/manage/upload-content/**"
        page.route(pattern, hold_first_chunk)
        with page.expect_request(lambda req: req.method == "PATCH" and "/manage/upload-content/" in req.url):
            picker.set_input_files(package)
        expect(page.locator("#edit-platform")).to_have_attribute("readonly", "")
        expect(page.locator("#edit-architecture")).to_have_attribute("readonly", "")
        expect(page.locator("#build")).to_have_attribute("readonly", "")
        unsaved_notes = "Keep this unsaved while inspection finishes"
        page.locator("#notes").fill(unsaved_notes)
        edit_revision = page.locator('input[name="Edit.ExpectedRevision"]').input_value()
        held[0].continue_()
        page.unroute(pattern, hold_first_chunk)

        expect(page.locator("[data-inspection-format]")).not_to_have_text("")
        expect(page.locator("#notes")).to_have_value(unsaved_notes)
        expect(page.locator('input[name="Edit.ExpectedRevision"]')).to_have_value(edit_revision)
        page.reload()
        picker = page.locator("[data-package-file]")
        ready = manage("GET", path)
        inspection = ready["currentArtifact"]["inspection"]
        assert inspection["status"] == "detected"
        if inspection.get("suggestedPlatform"):
            expect(page.locator("#edit-platform")).to_have_value(ready["platform"])
        if inspection.get("suggestedArchitecture") and inspection["confidence"] == "high":
            expect(page.locator("#edit-architecture")).to_have_value(ready["architecture"])
        if inspection.get("suggestedBuild") is not None:
            expect(page.locator("#build")).to_have_value(str(ready["build"]))
        expect(page.locator("#edit-platform")).not_to_have_attribute("readonly", "")
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")

        if inspection["format"] == "apk":
            override = int(inspection["suggestedBuild"]) + 1
            page.locator("#build").fill(str(override))
            page.get_by_role("button", name="Save changes").click()
            expect(page.locator("[data-publish-inspection-warning]")).to_be_visible()
            assert manage("GET", path)["build"] == override

            page.on("dialog", lambda dialog: dialog.accept())
            page.locator("[data-remove-artifact]").click()
            expect(page.locator("[data-current-artifact]")).to_be_hidden()
            picker.set_input_files(package)
            expect(page.locator("[data-inspection-format]")).to_have_text("APK")
            expect(page.locator("#build")).to_have_value(str(inspection["suggestedBuild"]))
            assert manage("GET", path)["build"] == inspection["suggestedBuild"]

        final = manage("GET", path)
        expected_bytes = package.read_bytes()
        page.locator("[data-publish-button]").click()
        page.wait_for_url("**/releases/**")
        download = page.locator("a[download]")
        expect(download).to_be_visible()
        href = download.get_attribute("href")
        response = api.get(href)
        assert response.ok and response.body() == expected_bytes
        assert final["platform"] in page.locator("body").inner_text()

        browser.close()
        api.dispose()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_url")
    parser.add_argument("ci_key")
    parser.add_argument("totp_secret")
    parser.add_argument("package", type=Path)
    args = parser.parse_args()
    check_installer_inspection(args.base_url.rstrip("/"), args.ci_key, args.totp_secret, args.package.resolve())
    print("Edge: verified upload locking, package detection, editable overrides and replacement re-application.")
