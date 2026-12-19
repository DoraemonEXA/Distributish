"""Check both release kinds on the admin pages using an authenticated Edge page."""
from playwright.sync_api import expect


def check_channel_parameters(page, ci):
    overview = ci.base + "/admin/apps/release-ui"
    path = "/apps/release-ui/channels/stable/parameters"
    testing_path = "/apps/release-ui/channels/testing/parameters"
    channels = page.get_by_role("region", name="Channel parameters", exact=True)
    stable = channels.get_by_role("link", name="stable Edit parameters", exact=True)
    expect(stable).to_contain_text("Edit parameters")
    stable.click()
    page.wait_for_url(ci.base + "/admin" + path)
    form = page.locator("[data-parameter-form]")
    revision = form.locator('[name="Parameters.ExpectedRevision"]')
    expect(form.locator(".parameter-preset")).to_have_count(2)
    expect(form.locator("#parameter-value-0")).to_have_value("")
    form.locator("#parameter-value-0").fill("120")
    form.locator("#parameter-value-1").fill("35")
    rows = form.locator("[data-custom-parameter]")
    for key, kind, value in (("notice", "string", "Update soon"), ("test", "integer", "-42"),
                             ("available", "boolean", "false")):
        form.locator("[data-add-parameter]").click()
        rows.last.locator("[data-parameter-key]").fill(key)
        rows.last.locator("[data-parameter-type]").select_option(kind)
        field = rows.last.locator('[data-field="Value"]')
        if kind == "boolean":
            field.select_option(value)
        else:
            field.fill(value)
    save = form.locator('button[type="submit"]')
    save.click()
    expect(revision).to_have_value("2")
    values = {"min_app_build": 120, "min_resource_version": 35, "notice": "Update soon",
              "test": -42, "available": False}
    assert ci.manage("GET", path)["parameters"] == values
    page.reload()
    expect(form.locator("#parameter-value-0")).to_have_value("120")
    expect(form.locator("#parameter-value-1")).to_have_value("35")
    form.locator("#parameter-value-1").clear()
    rows.first.locator("[data-remove-parameter]").click()
    rows.first.locator("[data-parameter-type]").select_option("string")
    save.click()
    expect(revision).to_have_value("3")
    del values["notice"]
    del values["min_resource_version"]
    values["test"] = "-42"
    assert ci.manage("GET", path)["parameters"] == values
    assert ci.manage("GET", testing_path)["parameters"] == {}
    page.set_viewport_size({"width": 390, "height": 844})
    page.locator("button[name=culture]").click()
    expect(page.locator("h1")).to_have_text("渠道参数")
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
    page.get_by_role("link", name="返回应用", exact=True).click()
    page.wait_for_url(overview)
    testing = page.get_by_role("link", name="testing 编辑参数", exact=True)
    expect(testing).to_be_in_viewport()
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
    testing.focus()
    page.keyboard.press("Enter")
    page.wait_for_url(ci.base + "/admin" + testing_path)
    expect(rows).to_have_count(0)
    expect(form.locator("#parameter-value-0")).to_have_value("")
    form.locator("#parameter-value-0").fill("0")
    save.click()
    expect(revision).to_have_value("2")
    assert ci.manage("GET", testing_path)["parameters"] == {"min_app_build": 0}
    assert ci.manage("GET", path)["parameters"] == values
    page.locator("button[name=culture]").click()
    expect(page.locator("h1")).to_have_text("Channel parameters")
    assert page.goto(ci.base + "/missing-parameter-page").status == 404
    expect(page.locator("h1")).to_have_text("Page not found")
    page.goto(overview)


def check_release_sections(page, ci, package):
    overview = ci.base + "/admin/apps/release-ui"
    runtime = "runtime-" + "a" * 85
    page.goto(ci.base + "/admin?create=true")
    page.evaluate("window.adminFormDocument = true")
    expect(page.get_by_role("radio", name="Private")).to_be_checked()
    page.locator("#app-id").fill("release-ui")
    page.locator("#app-name").fill("Release tools")
    page.get_by_role("button", name="Create application").click()
    page.wait_for_url(overview)
    assert page.evaluate("window.adminFormDocument === true")

    page.locator("#display-name").fill("Release UI")
    page.get_by_role("button", name="Save settings").click()
    expect(page.get_by_role("heading", level=1)).to_have_text("Release UI")
    assert page.evaluate("window.adminFormDocument === true")
    page.locator("#channel-id").fill("invalid channel")
    page.get_by_role("button", name="Add channel").click()
    expect(page.locator("form [role=alert]")).to_contain_text("lowercase")
    expect(page.locator("#channel-id")).to_have_value("invalid channel")
    assert page.evaluate("window.adminFormDocument === true")
    page.locator("#channel-id").fill("testing")
    page.get_by_role("button", name="Add channel").click()
    expect(page.get_by_role("link", name="testing Edit parameters", exact=True)).to_be_visible()
    assert page.evaluate("window.adminFormDocument === true")
    check_channel_parameters(page, ci)
    page.evaluate("window.adminFormDocument = true")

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
    assert page.evaluate("window.adminFormDocument === true")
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
    page.evaluate("window.adminFormDocument = true")
    page.locator("[data-package-file]").set_input_files(package)
    page.get_by_role("button", name="Publish build 1", exact=True).click()
    page.wait_for_url("**/releases/*")
    assert page.evaluate("window.adminFormDocument === true")
    release_url = page.url
    page.goto(overview)
    visitor = page.context.browser.new_page()
    for visibility, status in [("Private", 404), ("Public", 200), ("Private", 404)]:
        choice = page.get_by_role("radio", name=visibility)
        if not choice.is_checked():
            revision = page.locator('[name="EditApp.ExpectedRevision"]')
            next_revision = int(revision.input_value()) + 1
            choice.check()
            page.get_by_role("button", name="Save settings").click()
            expect(revision).to_have_value(str(next_revision))
        assert visitor.goto(release_url).status == status
        assert visitor.goto(ci.base + "/apps/release-ui").status == status
        visitor.goto(ci.base + "/")
        expect(visitor.locator('a[href="/apps/release-ui"]').first).to_have_count(1 if status == 200 else 0)
    visitor.close()
    page.goto(resource_editor)
    page.locator("[data-package-file]").set_input_files(package)
    page.locator(".resource-selection summary").click()
    page.locator('input[name="installerId"]').check()
    page.get_by_role("button", name="Save selection").click()
    page.get_by_role("button", name="Publish resource 1", exact=True).click()
    page.wait_for_url(overview)
    expect(builds.get_by_role("link", name="Open store page")).to_be_visible()
    expect(resources.get_by_role("link", name="Open store page")).to_have_count(0)
    disposable = ci.manage("POST", "/drafts", json={
        "appId": "release-ui", "channelId": "testing", "platform": "windows",
        "architecture": "x64", "displayVersion": "preview", "build": 1,
    })
    page.goto(ci.base + "/admin/drafts/" + disposable["id"])
    page.evaluate("window.adminFormDocument = true")
    page.get_by_text("Review and confirm", exact=True).click()
    page.get_by_role("button", name="Discard build 1").click()
    page.wait_for_url(overview)
    assert page.evaluate("window.adminFormDocument === true")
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

    page.goto(overview)
    zone = page.locator("#danger-zone")
    build_id = build_editor.rsplit("/", 1)[1]
    resource_id = resource_editor.rsplit("/", 1)[1]
    zone.locator("summary").click()
    zone.locator("select").select_option(build_id)
    zone.get_by_role("button", name="Review deletion").click()
    expect(zone).to_contain_text("Becomes invalid")
    expect(zone).to_contain_text("last published installer")
    zone.get_by_role("link", name="Cancel").click()
    expect(release).to_be_visible()
    zone.locator("summary").click()
    zone.locator("select").select_option(build_id)
    zone.get_by_role("button", name="Review deletion").click()
    form = zone.locator("form")
    missing_token = page.request.post(ci.base + form.get_attribute("action"), form={
        "reviewed": form.locator("[name=reviewed]").input_value(), "confirmation": "1"})
    assert missing_token.status == 400
    zone.get_by_label("Type build number 1").fill("2")
    zone.get_by_role("button", name="Delete build 1").click()
    expect(zone.get_by_role("alert")).to_contain_text("Enter the displayed version")
    zone.locator("[name=confirmation]").fill("1")
    zone.get_by_role("button", name="Delete build 1").click()
    expect(zone.get_by_role("status")).to_have_text("Release removed.")

    for width in (1440, 390):
        page.set_viewport_size({"width": width, "height": 900})
        for language, deleted, invalid in [("en", "Deleted", "Invalid"), ("zh-CN", "已删除", "已失效")]:
            page.goto(overview)
            if page.locator("html").get_attribute("lang") != language:
                page.locator("button[name=culture]").click()
            for section, status in [("#app-builds", deleted), ("#resources", invalid)]:
                history = page.locator(section + " .release-history")
                expect(history.locator("summary")).to_contain_text("1")
                history.locator("summary").click()
                expect(history.locator(".badge")).to_contain_text(status)
                expect(history.locator("time")).to_have_count(2)
                expect(history.locator("a")).to_have_count(0)
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
            zone.locator("summary").click()
            zone.locator("select").select_option(resource_id)
            zone.get_by_role("button").click()
            expect(zone.get_by_label("Type resource version 1" if language == "en" else "输入资源版本号 1")).to_be_visible()
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")

    zone.locator("[name=confirmation]").fill("1")
    zone.get_by_role("button", name="删除资源 1").click()
    expect(zone.get_by_role("status")).to_have_text("已移除该版本。")
    target = dict(appId="release-ui", channelId="stable", platform="windows", architecture="x64")
    for build in range(2, 8):
        draft = ci.manage("POST", "/drafts", json={**target, "build": build, "displayVersion": str(build)})
        ci.upload(draft, package)
        ci.publish(draft)
    for language, status in [("zh-CN", "已过期"), ("en", "Stale")]:
        page.goto(overview)
        if page.locator("html").get_attribute("lang") != language:
            page.locator("button[name=culture]").click()
        history = builds.locator(".release-history") if language == "en" else page.locator("#app-builds .release-history")
        expect(history.locator("summary")).to_contain_text("2")
        history.locator("summary").click()
        expect(history.locator("[data-status=Stale]")).to_contain_text(status)
    print("Edge: verified deletion, cancellation, antiforgery, and Stale, Invalid and Deleted history in English and Chinese.")
