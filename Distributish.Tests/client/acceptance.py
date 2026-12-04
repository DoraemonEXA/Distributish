"""Run against a new temporary Kestrel data root. Build Release first.
Dependencies: cryptography, requests, pyxdelta. All credentials and uploads are disposable.
"""
import argparse
import base64
import hashlib
from contextlib import closing, contextmanager
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time

import pyxdelta
import requests
from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from verify_update import apply_signed_update, apply_update, choose_patch, digest, verify_manifest


@contextmanager
def server(work, environment, base):
    project = Path(__file__).resolve().parents[2] / "Distributish"
    with (work / "server.log").open("ab") as log:
        proc = subprocess.Popen(["dotnet", str(project / "bin/Release/net10.0/Distributish.dll"), "--urls", base],
                                cwd=project, stdout=log, stderr=subprocess.STDOUT, env=environment)
        try:
            for _ in range(150):
                if proc.poll() is not None:
                    raise RuntimeError((work / "server.log").read_text(errors="replace")[-2000:])
                try:
                    if requests.get(base + "/", timeout=1).ok:
                        break
                except requests.ConnectionError:
                    pass
                time.sleep(.1)
            else:
                raise RuntimeError("Kestrel did not start")
            yield
        finally:
            proc.terminate()
            proc.wait(timeout=15)


class Publisher:
    def __init__(self, base, token):
        self.base = base
        self.http = requests.Session()
        self.http.headers["Authorization"] = "Bearer " + token

    def call(self, method, path, **kwargs):
        response = self.http.request(method, self.base + path, timeout=20, **kwargs)
        response.raise_for_status()
        return response

    def manage(self, method, path, **kwargs):
        return self.call(method, "/api/v1/manage" + path, **kwargs).json()

    def upload(self, draft, file, patch=None):
        target = ({"resourceVersion": draft["resourceVersion"], "patch": patch}
                  if draft["resourceVersion"] is not None else {"build": draft["build"]})
        sha = digest(file)
        reservation = {"fileName": file.name, "length": file.stat().st_size, "sha256": sha, "preferDirect": True, **target}
        reserve = f"/drafts/{draft['id']}/uploads"
        row = self.manage("POST", reserve, json=reservation)
        if row.get("direct"):
            self.upload_direct(row, file)
            return self.wait_ready(row)
        content = file.read_bytes()
        metadata = {"sessionId": row["id"], "releaseId": draft["id"], "filename": file.name, "sha256": sha}
        fields = ",".join(k + " " + base64.b64encode(v.encode()).decode() for k, v in metadata.items())
        headers = {"Tus-Resumable": "1.0.0"}
        created = self.call("POST", row["uploadUrl"], headers={
            **headers, "Upload-Length": str(len(content)), "Upload-Metadata": fields})
        url = created.headers["Location"]
        if url.startswith(self.base): url = url[len(self.base):]
        split = len(content) // 2
        for start, end in [(0, split), (split, len(content))]:
            if start:
                # The retry knows only the draft and the source file. Recover the existing tus resource.
                resumed = self.manage("POST", reserve, json=reservation)
                assert resumed["id"] == row["id"] and resumed["resourceUrl"] == url
            offset = self.call("HEAD", url, headers=headers).headers["Upload-Offset"]
            assert int(offset) == start
            self.call("PATCH", url, headers={**headers, "Upload-Offset": offset,
                      "Content-Type": "application/offset+octet-stream"}, data=content[start:end])
        return self.wait_ready(row)

    def upload_direct(self, row, file):
        api = "/uploads/" + row["id"] + "/multipart"
        with file.open("rb") as source:
            while True:
                step = self.manage("POST", api + "/next")
                if step["done"]:
                    return
                if step.get("verifyUrl"):
                    checksum = hashlib.sha256()
                    received = 0
                    with requests.get(step["verifyUrl"], stream=True, timeout=60, allow_redirects=False) as response:
                        response.raise_for_status()
                        if response.status_code != 200:
                            raise ValueError("Unexpected bucket response")
                        for chunk in response.iter_content(1024 * 1024):
                            received += len(chunk)
                            if received > row["length"]:
                                raise ValueError("Stored object exceeds declared length")
                            checksum.update(chunk)
                    if received != row["length"]:
                        raise ValueError("Incomplete verification read")
                    self.manage("POST", api + "/verify", json={"sha256": checksum.hexdigest()})
                    return
                source.seek(step["offset"])
                chunk = source.read(step["length"])
                if len(chunk) != step["length"]:
                    raise ValueError("Source file changed")
                # Never forward the management session's bearer token to a bucket.
                response = requests.put(step["putUrl"], data=chunk, timeout=120, allow_redirects=False)
                response.raise_for_status()
                if response.status_code != 200:
                    raise ValueError("Unexpected bucket response")

    def wait_ready(self, row):
        for _ in range(100):
            result = self.manage("GET", "/uploads/" + row["id"])
            if result["status"] == "ready": return result["artifact"]
            time.sleep(.1)
        raise RuntimeError(f"Upload did not become ready: {result['status']}")

    def publish(self, draft):
        latest = self.manage("GET", "/drafts/" + draft["id"])
        return self.manage("POST", f"/drafts/{draft['id']}/publish", json={"expectedRevision": latest["revision"]})

    def select(self, draft, installers):
        latest = self.manage("GET", "/drafts/" + draft["id"])
        return self.manage("PUT", f"/drafts/{draft['id']}/installers",
                           json={"expectedRevision": latest["revision"], "installerIds": installers})


def run(work, browser):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        base = "http://127.0.0.1:" + str(sock.getsockname()[1])
    key = ec.generate_private_key(ec.SECP256R1())
    private = work / "private.pem"
    private.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                          serialization.NoEncryption()))
    env = dict(os.environ, ASPNETCORE_ENVIRONMENT="Development", Distributish__DataRoot=str(work / "data"),
               Distributish__CiKey=secrets.token_urlsafe(32), Distributish__SigningKeyPath=str(private),
               Distributish__AdminTotpSecret=base64.b32encode(secrets.token_bytes(20)).decode())
    ci = Publisher(base, env["Distributish__CiKey"])
    target = dict(appId="demo", channelId="stable", platform="windows", architecture="x64")
    state = dict(app_id="demo", channel="stable", platform="windows", architecture="x64",
                 build=121, resource_version=35, runtime_version="R")
    source, full, patch, result = [work / name for name in ("source35.bin", "full36.bin", "35-36.vcdiff", "installed.bin")]
    source.write_bytes(b"resource pack v35\n" * 12000)
    full.write_bytes(source.read_bytes()[:130001] + b"changed content" + source.read_bytes()[131000:])
    pyxdelta.run(str(source), str(full), str(patch))
    assert patch.read_bytes()[:3] == bytes.fromhex("D6C3C4")
    with server(work, env, base):
        ci.manage("POST", "/apps", json={"id": "demo", "displayName": "M4 acceptance"})
        ids = []
        for build in (120, 121):
            draft = ci.manage("POST", "/drafts", json={**target, "build": build, "displayVersion": str(build)})
            ci.upload(draft, source)
            ids.append(ci.publish(draft)["id"])
        for version, pack in [(35, source), (36, full)]:
            resource = ci.manage("POST", "/resource-drafts", json={**target, "resourceVersion": version, "runtimeVersion": "R"})
            artifact = ci.upload(resource, pack)
            if version == 35:
                ci.upload(resource, patch, {"sourceVersion": 34, "sourceSha256": digest(source), "format": "vcdiff"})
            if version == 36:
                ci.upload(resource, patch, {"sourceVersion": 35, "sourceSha256": digest(source), "format": "vcdiff"})
                assert ci.manage("GET", "/drafts/" + resource["id"])["currentArtifact"] == artifact
            ci.select(resource, ids)
            published = ci.publish(resource)
        assert apply_update(base, state, key.public_key(), result, source) == "patch"
        assert result.read_bytes() == full.read_bytes()
        assert apply_update(base, dict(state, resource_version=34), key.public_key(), result, source) == "full"
        assert result.read_bytes() == full.read_bytes()
        url = published["releaseUrl"]
        raw = requests.get(base + url).content
        signature = requests.get(base + url.replace(".json", ".sig")).content
        other_source = work / "alternate35.bin"
        other_source.write_bytes(b"another installer build with a different resource 35")
        assert apply_signed_update(base, dict(state, build=120), key.public_key(), result, other_source, raw, signature) == "full"
        assert result.read_bytes() == full.read_bytes()
        manifest = verify_manifest(raw, signature, key.public_key(), state)
        direct = manifest["patches"][0]
        alternate = dict(direct, format="bsdiff", file=dict(direct["file"], length=direct["file"]["length"] + 1))
        alternatives = dict(manifest, patches=[alternate, direct])
        assert choose_patch(alternatives, 35, digest(source), {"vcdiff", "bsdiff"}) == direct
        assert choose_patch(manifest, 35, digest(source), {"bsdiff"}) is None
        with closing(sqlite3.connect(work / "data" / "distributish.db")) as db:
            storage_key, = db.execute("SELECT StorageKey FROM Artifacts WHERE lower(Id) = ?", (artifact["id"],)).fetchone()
        served = work / "data" / "artifacts" / storage_key
        result.write_bytes(other_source.read_bytes())
        try:
            served.write_bytes(bytes([full.read_bytes()[0] ^ 1]) + full.read_bytes()[1:])
            try:
                apply_update(base, state, key.public_key(), result, other_source)
            except ValueError as error:
                assert "verification" in str(error)
            else:
                raise AssertionError("Corrupt full pack accepted")
            assert result.read_bytes() == other_source.read_bytes()
        finally:
            served.write_bytes(full.read_bytes())
        for data, verifier, installed in [(raw + b" ", key.public_key(), state),
                                          (raw, ec.generate_private_key(ec.SECP256R1()).public_key(), state),
                                          (raw, key.public_key(), dict(state, architecture="arm64")),
                                          (raw, key.public_key(), dict(state, build=119))]:
            try:
                verify_manifest(data, signature, verifier, installed)
            except (InvalidSignature, ValueError):
                continue
            raise AssertionError("Unsafe manifest accepted")
        for entry, local in [(manifest["full"], full), (direct["file"], patch)]:
            part = requests.get(base + entry["url"], headers={"Range": "bytes=1-8"})
            assert part.status_code == 206 and part.content == local.read_bytes()[1:9]
            assert part.headers["ETag"].upper() == '"' + entry["sha256"].upper() + '"'
    with server(work, env, base):
        assert requests.get(base + url).content == raw
        assert requests.get(base + url.replace(".json", ".sig")).content == signature
        # Publish a real, signed patch whose bytes pass transport verification but cannot be decoded.
        bad = work / "bad.vcdiff"
        bad.write_bytes(b"build tool produced invalid delta")
        later = ci.manage("POST", "/resource-drafts", json={**target, "resourceVersion": 37, "runtimeVersion": "R"})
        ci.upload(later, full)
        ci.upload(later, bad, {"sourceVersion": 35, "sourceSha256": digest(source), "format": "vcdiff"})
        ci.upload(later, bad, {"sourceVersion": 35, "sourceSha256": digest(other_source), "format": "unsupported"})
        ci.select(later, ids)
        ci.publish(later)
        assert apply_update(base, state, key.public_key(), result, source) == "full"
        assert result.read_bytes() == full.read_bytes()
        assert apply_update(base, state, key.public_key(), result, other_source) == "full"
        assert result.read_bytes() == full.read_bytes()
        print(f"Verified patch, full fallback, failed decoder, target/signature checks, Range and restart; SHA-256 {digest(result)}", flush=True)
        if browser:
            from browser_upload import check_publisher
            check_publisher(ci, work, target, ids, source, env["Distributish__AdminTotpSecret"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--browser", action="store_true", help="also run the publisher workflow with Playwright and installed Edge")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="distributish-m4-") as directory:
        run(Path(directory), args.browser)
