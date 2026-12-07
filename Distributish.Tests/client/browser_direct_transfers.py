"""Run a 64 MiB Edge transfer against local Kestrel and Moto. Build Release first.

Uses the acceptance.py dependencies plus boto3, moto[server], Playwright and installed Edge.
"""
import base64
import logging
import os
from pathlib import Path
import secrets
import socket
import tempfile
from urllib.parse import parse_qs, urlsplit

import boto3
import requests
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from moto.server import ThreadedMotoServer
from playwright.sync_api import expect, sync_playwright

from acceptance import Publisher, server
from browser_upload import totp
from verify_update import apply_update, digest


def exercise(work, bucket_url, bucket):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{sock.getsockname()[1]}"
    storage = boto3.client("s3", endpoint_url=bucket_url, aws_access_key_id="local",
                           aws_secret_access_key="local-secret", region_name="us-east-1")
    storage.create_bucket(Bucket=bucket)
    other_rule = {"ID": "other-app", "AllowedOrigins": [base, "https://another-site.example"],
                  "AllowedMethods": ["GET"], "AllowedHeaders": ["range"], "ExposeHeaders": ["ETag"], "MaxAgeSeconds": 60}
    key = ec.generate_private_key(ec.SECP256R1())
    pem = work / "signing.pem"
    pem.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                      serialization.NoEncryption()))
    env = dict(os.environ, ASPNETCORE_ENVIRONMENT="Development", Distributish__DataRoot=str(work / "data"),
               Distributish__SigningKeyPath=str(pem), Distributish__CiKey=secrets.token_hex(32),
               Distributish__AdminTotpSecret=base64.b32encode(secrets.token_bytes(20)).decode())
    ci = Publisher(base, env["Distributish__CiKey"])
    source = work / "release.zip"
    source.write_bytes(os.urandom(64 * 1024 * 1024))
    state = dict(app_id="demo", channel="stable", platform="windows", architecture="x64", build=119)
    parts, reads, tus_requests = [], [], []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        context = browser.new_context(locale="en-US", viewport={"width": 390, "height": 844})
        page = context.new_page()
        page.set_default_timeout(30000)
        page.on("request", lambda r: tus_requests.append(r.method) if "/manage/upload-content" in r.url else None)
        blocked = {"part": True, "read": True}

        def intercept(route):
            request = route.request
            query = parse_qs(urlsplit(request.url).query)
            assert "authorization" not in request.headers and "requestverificationtoken" not in request.headers
            if request.method == "PUT":
                number = int(query["partNumber"][0])
                if number == 3 and blocked["part"]:
                    return route.abort()
                parts.append(number)
            if request.method == "GET":
                if blocked["read"]:
                    # Simulate a previously issued URL expiring before the GET reaches storage.
                    return route.fulfill(status=403, headers={"Access-Control-Allow-Origin": base},
                                         body="<Error><Code>AccessDenied</Code><Message>Request has expired</Message></Error>")
                reads.append(request.url.split("?")[0])
            route.continue_()

        page.route(bucket_url + "/**", intercept)
        with server(work, env, base):
            page.goto(base + "/admin")
            page.locator("#code").fill(totp(env["Distributish__AdminTotpSecret"]))
            page.get_by_role("button", name="Sign in", exact=True).click()
            page.get_by_role("link", name="Custom S3", exact=True).click()
            form = page.locator("form").filter(has=page.locator("#bucket-endpoint"))
            for name, value in dict(endpoint=bucket_url, bucket=bucket, accessKey="local",
                                    secretKey="local-secret").items():
                form.locator(f"[name={name}]").fill(value)
            form.get_by_role("button", name="Test and activate").click()
            expect(page.get_by_text("Storage settings saved.")).to_be_visible()
            page.locator(".destination summary").click()
            page.get_by_role("link", name="Edit allowed origins").click()
            origins = page.get_by_label("Allowed origins", exact=True)
            save_cors = page.get_by_role("button", name="Save bucket CORS")
            saved = page.get_by_text("Bucket CORS settings saved.", exact=True)
            expect(origins).to_have_value(base)
            save_cors.click()
            expect(saved).to_be_visible()
            managed_id = storage.get_bucket_cors(Bucket=bucket)["CORSRules"][0]["ID"]
            origins.fill("")
            save_cors.click()
            expect(page.get_by_text("This destination has no saved rule.", exact=False)).to_be_visible()
            try:
                storage.get_bucket_cors(Bucket=bucket)
            except storage.exceptions.ClientError as error:
                assert error.response["Error"]["Code"] == "NoSuchCORSConfiguration"
            else:
                raise AssertionError("The last rule was not removed")
            storage.put_bucket_cors(Bucket=bucket, CORSConfiguration={"CORSRules": [other_rule]})
            page.get_by_role("button", name="Test direct transfers").click()
            storage_error = page.locator("#release-storage .form-error")
            expect(storage_error).to_contain_text("CORS")
            expect(storage_error).to_contain_text("GET")
            expect(storage_error).to_contain_text("PUT")
            expect(storage_error).to_contain_text(base)
            storage_panel = page.locator("#release-storage")
            expect(storage_panel).to_contain_text("Direct uploads · Supported")
            expect(storage_panel).to_contain_text("Direct downloads · Supported")
            page.locator(".destination summary").click()
            page.get_by_role("link", name="Edit allowed origins").click()
            cors_page = page.url
            ci.manage("POST", "/apps", json=dict(id="demo", displayName="Demo", isPublicInStore=True))
            draft = ci.manage("POST", "/drafts", json=dict(appId="demo", channelId="stable", platform="windows",
                              architecture="x64", build=120, displayVersion="1.0.0"))
            route = "/admin/drafts/" + draft["id"]
            page.goto(base + route)
            picker = page.locator("[data-package-file]")
            expect(picker).to_be_enabled()
            picker.set_input_files(source)
            upload_error = page.locator("[data-upload-error]")
            expect(upload_error).to_contain_text("CORS", timeout=45000)
            expect(upload_error).to_contain_text("GET")
            expect(upload_error).to_contain_text("PUT")
            expect(upload_error).to_contain_text(base)
            assert not parts
            page.goto(cors_page)
            origins.fill(base + "/admin")
            save_cors.click()
            expect(page.get_by_text("Enter exact HTTP or HTTPS origins", exact=False)).to_be_visible()
            assert storage.get_bucket_cors(Bucket=bucket)["CORSRules"] == [other_rule]
            stale = context.new_page()
            stale.goto(cors_page)
            origins.fill(base + "\nhttps://STAGING.example:443/\n" + base)
            save_cors.click()
            expect(saved).to_be_visible()
            page.reload()
            expect(origins).to_have_value(base + "\nhttps://staging.example")
            rules = storage.get_bucket_cors(Bucket=bucket)["CORSRules"]
            assert rules == [other_rule, {"ID": managed_id, "AllowedOrigins": [base, "https://staging.example"],
                                         "AllowedMethods": ["GET", "PUT"], "AllowedHeaders": ["*"],
                                         "MaxAgeSeconds": 3000}]
            stale.get_by_label("Allowed origins", exact=True).fill("https://stale.example")
            stale.get_by_role("button", name="Save bucket CORS").click()
            expect(stale.get_by_text("The bucket’s allowed origins changed.", exact=False)).to_be_visible()
            stale.close()
            assert storage.get_bucket_cors(Bucket=bucket)["CORSRules"] == rules
            origins.fill("")
            save_cors.click()
            expect(page.get_by_text("This destination has no saved rule.", exact=False)).to_be_visible()
            assert storage.get_bucket_cors(Bucket=bucket)["CORSRules"] == [other_rule]
            expect(origins).to_have_value(base)
            save_cors.click()
            expect(saved).to_be_visible()
            assert storage.get_bucket_cors(Bucket=bucket)["CORSRules"][-1]["AllowedOrigins"] == [base]
            page.get_by_role("button", name="Test direct transfers").click()
            tested = page.locator("#release-storage [role=status]")
            expect(tested).to_contain_text("CORS")
            expect(tested).to_contain_text(base)
            page.goto(base + route)
            expect(picker).to_be_enabled()
            with page.expect_request(lambda r: r.method == "PUT" and "partNumber=3" in r.url, timeout=45000):
                picker.set_input_files(source)
            assert parts == [1, 2]
            session = ci.manage("GET", "/drafts/" + draft["id"])["activeUpload"]
            assert session["offset"] == 32 * 1024 * 1024
            ci_draft = ci.manage("POST", "/drafts", json=dict(appId="demo", channelId="stable", platform="windows",
                                 architecture="x64", build=121, displayVersion="1.0.1"))
            reserve = dict(fileName=source.name, length=source.stat().st_size, sha256=digest(source),
                           build=121, preferDirect=True)
            ci_session = ci.manage("POST", "/drafts/" + ci_draft["id"] + "/uploads", json=reserve)
            next_part = "/uploads/" + ci_session["id"] + "/multipart/next"
            with source.open("rb") as payload:
                for number in (1, 2):
                    step = ci.manage("POST", next_part)
                    assert step["partNumber"] == number
                    requests.put(step["putUrl"], data=payload.read(step["length"]), timeout=30).raise_for_status()
            page.goto("about:blank")

        with server(work, env, base):
            assert ci.manage("POST", next_part)["offset"] == 32 * 1024 * 1024
            assert ci.upload(ci_draft, source)["sha256"] == digest(source)
            blocked["part"] = False
            page.goto(base + route)
            expect(picker).to_be_enabled()
            with page.expect_request(lambda r: r.method == "GET" and r.url.startswith(bucket_url), timeout=45000):
                picker.set_input_files(source)
            expect(page.locator("[data-upload-error]")).to_be_visible()
            assert ci.manage("GET", "/uploads/" + session["id"])["sealed"]
            blocked["read"] = False
            page.reload()
            expect(page.locator("[data-artifact-name]")).to_have_text(source.name, timeout=45000)
            assert parts == [1, 2, 3, 4] and reads and not tus_requests
            assert not any((work / "data" / "uploads").iterdir())
            assert not any((work / "data" / "artifacts").iterdir())
            assert ci.manage("GET", "/uploads/" + session["id"])["artifact"]["sha256"] == digest(source)
            published = ci.publish(draft)
            page.goto(base + published["releaseUrl"])
            link = page.locator("a[download]")
            expect(link).to_have_attribute("href", published["downloadUrl"] + "?direct=1")
            with page.expect_download() as download:
                link.click()
            path = work / "downloaded.zip"
            download.value.save_as(path)
            assert download.value.suggested_filename == source.name
            assert digest(path) == digest(source)
            assert apply_update(base, state, key.public_key(), path) == "full"
            assert digest(path) == digest(source)
            assert page.goto(base + "/unknown-direct-route").status == 404
            browser.close()
    print("CORS blocked before transfer. Edge and CI resumed at 32 MiB after restart. Edge renewed an expired verification link after reload, downloaded the named artifact, and the signed updater passed.")


if __name__ == "__main__":
    logging.getLogger("werkzeug").setLevel(logging.ERROR)
    mock = ThreadedMotoServer(ip_address="127.0.0.1", port=0, verbose=False)
    mock.start()
    try:
        with tempfile.TemporaryDirectory(prefix="distributish-direct-browser-") as directory:
            exercise(Path(directory), f"http://127.0.0.1:{mock.get_host_and_port()[1]}", "direct-test")
    finally:
        mock.stop()
