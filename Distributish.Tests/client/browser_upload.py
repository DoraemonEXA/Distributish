"""Exercise a resource draft in an isolated Edge profile against the acceptance site."""
import base64
import hmac
import os
import time

import pyxdelta
from playwright.sync_api import expect, sync_playwright
from browser_release_sections import check_release_sections
from verify_update import digest


def totp(secret):
    step = int(time.time() // 30).to_bytes(8, "big")
    mac = hmac.digest(base64.b32decode(secret), step, "sha1")
    offset = mac[-1] & 15
    code = int.from_bytes(mac[offset:offset + 4], "big") & 0x7fffffff
    return f"{code % 1_000_000:06d}"


def check_publisher(ci, work, target, installers, source, secret):
    draft = ci.manage("POST", "/resource-drafts", json={**target, "resourceVersion": 38, "runtimeVersion": "R"})
    path = "/drafts/" + draft["id"]
    full, patch = work / "browser38.pack", work / "browser35-38.vcdiff"
    full.write_bytes(os.urandom(9 * 1024 * 1024))
    pyxdelta.run(str(source), str(full), str(patch))
    chunk = 8 * 1024 * 1024
    assert patch.stat().st_size > chunk

    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        page = browser.new_page(viewport={"width": 390, "height": 844}, locale="en-US")
        page.set_default_timeout(20000)
        page.goto(ci.base + "/admin" + path)
        page.locator("#code").fill(totp(secret))
        page.get_by_role("button", name="Sign in", exact=True).click()
        picker = page.locator("[data-package-file]")
        expect(picker).to_be_enabled()
        page.evaluate("window.draftDocument = true")
        picker.set_input_files(full)
        chooser = page.locator(".resource-selection summary")
        expect(chooser).to_be_visible(timeout=45000)
        attached = ci.manage("GET", path)["currentArtifact"]
        assert attached["sha256"].upper() == digest(full)
        assert page.evaluate("window.draftDocument === true")
        expect(page.locator("[data-publish-button]")).to_be_disabled()
        page.locator("#purpose").select_option("patch")
        page.locator("#source-version").fill("35")
        page.locator("#source-sha").fill(digest(source))

        # Lose the connection after the server has committed the first browser chunk.
        def interrupt(route):
            if route.request.method == "PATCH" and route.request.headers.get("upload-offset") == str(chunk):
                route.abort("connectionreset")
            else:
                route.continue_()

        pattern = "**/manage/upload-content/**"
        page.route(pattern, interrupt)
        with page.expect_request(lambda req: req.method == "PATCH" and req.headers.get("upload-offset") == str(chunk),
                                 timeout=45000):
            picker.set_input_files(patch)
        active = ci.manage("GET", path)["activeUpload"]
        assert int(ci.manage("GET", "/uploads/" + active["id"])["offset"]) == chunk
        page.goto("about:blank")
        page.unroute(pattern)
        page.goto(ci.base + "/admin" + path)
        expect(page.locator("#purpose")).to_have_value("patch")
        expect(page.locator("#source-version")).to_have_value("35")
        expect(picker).to_be_enabled()
        # Hold the resumed PATCH while an enhanced form POST updates this draft.
        held_chunks = []

        def hold_chunk(route):
            if route.request.method == "PATCH":
                held_chunks.append(route)
            else:
                route.continue_()

        page.route(pattern, hold_chunk)
        page.evaluate("window.draftDocument = true")
        with page.expect_request(lambda req: req.method == "PATCH" and active["id"] in req.url
                                 and req.headers.get("upload-offset") == str(chunk), timeout=45000):
            picker.set_input_files(patch)
        notes = "Saved while the patch was uploading"
        page.locator("#notes").fill(notes)
        page.get_by_role("button", name="Save changes").click()
        expect(page.locator("[data-publish-notes]")).to_have_text(notes)
        assert page.evaluate("window.draftDocument === true")
        assert ci.manage("GET", path)["activeUpload"]["id"] == active["id"]
        assert len(held_chunks) == 1
        held_chunks[0].continue_()
        expect(page.locator("[data-remove-patch]")).to_be_visible(timeout=45000)
        page.unroute(pattern, hold_chunk)
        ready = ci.manage("GET", path)
        assert ready["lastUpload"]["id"] == active["id"] and ready["releaseNotes"] == notes
        assert page.evaluate("window.draftDocument === true")
        assert ready["currentArtifact"] == attached
        assert ready["patches"][0]["artifact"]["sha256"].upper() == digest(patch)
        remove_patch = page.locator("[data-remove-patch]")
        remove_patch.click()
        expect(remove_patch).to_have_count(0)
        assert page.evaluate("window.draftDocument === true")
        assert ci.manage("GET", path)["currentArtifact"] == attached
        page.locator("#purpose").select_option("patch")
        picker.set_input_files(patch)
        expect(remove_patch).to_be_visible(timeout=45000)
        chooser.click()
        for installer in installers:
            page.locator(f'input[value="{installer}"]').check()
        page.get_by_role("button", name="Save selection").click()
        expect(chooser).to_contain_text("(2)")
        for language in ("zh-CN", "en"):
            page.locator("button[name=culture]").click()
            expect(page.locator("html")).to_have_attribute("lang", language)
            expect(chooser).to_contain_text("(2)")
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), f"Overflow in {language}"
        # CI advances one selected installer after the user has reviewed the draft.
        higher = ci.manage("POST", "/resource-drafts", json={**target, "resourceVersion": 39, "runtimeVersion": "R"})
        ci.upload(higher, source)
        ci.select(higher, installers[1:])
        ci.publish(higher)
        publish = page.locator("[data-publish-button]")
        publish.click()
        expect(page.locator(".publish-panel [role=alert]")).to_contain_text(installers[1])
        assert ci.manage("GET", path)["currentArtifact"] == attached
        chooser.click()
        page.locator(f'input[value="{installers[1]}"]').uncheck()
        page.get_by_role("button", name="Save selection").click()
        expect(chooser).to_contain_text("(1)")
        publish.click()
        page.wait_for_url("**/admin/apps/demo")
        check_release_sections(page, ci, source)
        assert page.goto(ci.base + "/m4-unknown-route").status == 404
        browser.close()
    print("Edge: resumed the same patch at 8 MiB, retained the full artifact, verified both languages at 390px, recovered from a publish conflict and checked 404.")
