"""Check both release kinds on the admin pages using an authenticated Edge page."""
from playwright.sync_api import expect


def check_release_sections(page, ci, package):
    ci.manage("POST", "/apps", json={"id": "release-ui", "displayName": "Release UI"})
    overview = ci.base + "/admin/apps/release-ui"
    runtime = "runtime-" + "a" * 85
    page.goto(overview)

    builds = page.get_by_role("region", name="App builds", exact=True)
    resources = page.get_by_role("region", name="Resources", exact=True)
    expect(builds).to_contain_text("No app builds yet.")
    expect(resources).to_contain_text("No resource releases yet.")
    builds.get_by_role("link", name="New app build").click()
    expect(page.locator("#runtime")).to_have_count(0)
    page.get_by_label("Display version", exact=True).fill("1")
    page.get_by_label("Build", exact=True).fill("1")
    page.get_by_role("button", name="Save app build draft").click()
    expect(page.get_by_role("heading", level=1)).to_have_text("App build 1")
    build_editor = page.url

    page.goto(overview)
    resources.get_by_role("link", name="New resource release").click()
    expect(page.locator("#display-version")).to_have_count(0)
    page.get_by_label("Resource version", exact=True).fill("1")
    page.get_by_label("Runtime", exact=True).fill(runtime)
    page.get_by_role("button", name="Save resource draft").click()
    expect(page.get_by_role("heading", level=1)).to_have_text("Resource pack 1")
    resource_editor = page.url

    for width in (1440, 390):
        page.set_viewport_size({"width": width, "height": 900})
        for language, build_title, resource_title in [
            ("en", "App build 1", "Resource pack 1"), ("zh-CN", "应用构建 1", "资源包 1")
        ]:
            page.goto(overview)
            if page.locator("html").get_attribute("lang") != language:
                page.locator("button[name=culture]").click()
                expect(page.locator("html")).to_have_attribute("lang", language)
            for section, title, editor in [("#app-builds", build_title, build_editor),
                                           ("#resources", resource_title, resource_editor)]:
                row = page.locator(section + " .release-row")
                expect(row).to_have_count(1)
                expect(row).to_contain_text(title)
                expect(row).to_have_attribute("href", editor.removeprefix(ci.base))
                assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
                create_action = page.locator(section + " .release-heading a")
                create_action.focus()
                page.keyboard.press("Tab")
                expect(row).to_be_focused()
                expect(row).to_have_css("outline-style", "solid")
                create_action.click()
                expect(page.locator(section + " .create-panel form")).to_be_visible()
                assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
                row.click()
                expect(page.get_by_role("heading", level=1)).to_have_text(title)
                assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
                page.goto(overview)

    page.locator("button[name=culture]").click()
    expect(page.locator("html")).to_have_attribute("lang", "en")
    page.goto(build_editor)
    page.locator("[data-package-file]").set_input_files(package)
    page.get_by_role("button", name="Publish build 1", exact=True).click()
    page.wait_for_url("**/releases/*")
    release_url = page.url
    page.goto(resource_editor)
    page.locator("[data-package-file]").set_input_files(package)
    page.locator(".resource-selection summary").click()
    page.locator('input[name="installerId"]').check()
    page.get_by_role("button", name="Save selection").click()
    page.get_by_role("button", name="Publish resource 1", exact=True).click()
    page.wait_for_url(overview)
    expect(builds.get_by_role("link", name="Open store page")).to_be_visible()
    expect(resources.get_by_role("link", name="Open store page")).to_have_count(0)
    release = builds.get_by_role("link", name="App build 1", exact=False)
    expect(release).to_contain_text("View release")
    release.click()
    page.wait_for_url(release_url)
    page.goto(overview)
    manifest = resources.get_by_role("link", name="Resource pack 1", exact=False)
    expect(manifest).to_contain_text("View manifest")
    manifest.click()
    page.wait_for_url("**/manifest.json")
    assert page.request.get(page.url).json()["runtime_version"] == runtime
