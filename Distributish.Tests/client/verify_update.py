"""Independent M4 acceptance client. Requires cryptography; pyxdelta enables VCDIFF."""
import argparse
import hashlib
from http.client import HTTPException
import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.error import HTTPError
from urllib.parse import quote, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, build_opener

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, utils


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def site_url(base, path):
    parts = urlsplit(path)
    if parts.scheme or parts.netloc or not path.startswith("/") or path.startswith("//") or "\\" in path:
        raise ValueError("Expected a same-site root-relative URL")
    return base.rstrip("/") + path


def digest(path):
    sha = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            sha.update(block)
    return sha.hexdigest().upper()


def matches(path, entry):
    return path.is_file() and path.stat().st_size == entry["length"] and digest(path) == entry["sha256"].upper()


def download(http, base, entry, dest):
    count = 0
    url = site_url(base, entry["url"]) + "?direct=1"
    try:
        response = http.open(url)
    except HTTPError as redirect:
        with redirect:
            if redirect.code != 307:
                raise
            target = redirect.headers.get("Location", "")
            parts = urlsplit(target)
            local = ("localhost", "127.0.0.1", "::1")
            local_dev = urlsplit(base).hostname in local and parts.hostname in local and parts.scheme == "http"
            if (parts.scheme != "https" and not local_dev) or not parts.hostname or parts.username or parts.password:
                raise ValueError("Invalid bucket download URL")
        # A fresh request carries no credentials. Only this one artifact hop is permitted.
        response = http.open(target)
    with response, dest.open("wb") as output:
        while block := response.read(1024 * 1024):
            count += len(block)
            if count > entry["length"]:
                raise ValueError("File exceeds signed length")
            output.write(block)
    if not matches(dest, entry):
        raise ValueError("File failed verification")


def verify_manifest(raw, signature, public_key, state):
    if not isinstance(public_key, ec.EllipticCurvePublicKey) or not isinstance(public_key.curve, ec.SECP256R1):
        raise ValueError("Expected a pinned P-256 public key")
    if len(signature) != 64:
        raise ValueError("Invalid P1363 signature length")
    r, s = int.from_bytes(signature[:32], "big"), int.from_bytes(signature[32:], "big")
    public_key.verify(utils.encode_dss_signature(r, s), raw, ec.ECDSA(hashes.SHA256()))
    manifest = json.loads(raw.decode("utf-8"))
    if manifest["schema_version"] != 1 or any(manifest[name] != state[name] for name in
            ("app_id", "channel", "platform", "architecture")):
        raise ValueError("Manifest does not describe the requested target")
    if manifest["kind"] == "installer":
        if manifest["build"] <= state["build"]:
            raise ValueError("Installer build is not newer")
    elif manifest["kind"] == "resource":
        builds = {i["build"] for i in manifest["compatible_installers"]}
        if (state["build"] not in builds or state.get("runtime_version") != manifest["runtime_version"]
                or manifest["resource_version"] <= state.get("resource_version", 0)):
            raise ValueError("Resource does not apply to this installation")
    else:
        raise ValueError("Unknown release kind")
    return manifest


def choose_patch(manifest, version, sha, supported_formats):
    candidates = (p for p in manifest["patches"] if p["format"] in supported_formats
                  and p["source_version"] == version and p["source_sha256"].upper() == sha
                  and p["target_version"] == manifest["resource_version"])
    return min(candidates, key=lambda p: (p["file"]["length"], p["file"]["id"]), default=None)


def apply_update(base, state, key, output, source=None):
    http = build_opener(NoRedirects())
    params = {k: v for k, v in state.items() if k != "app_id"}
    path = "/api/v1/apps/" + quote(state["app_id"], safe="") + "/updates?" + urlencode(params)
    with http.open(site_url(base, path)) as response:
        discovered = json.load(response)
    if discovered["status"] == "no_update":
        return "no_update"
    if discovered["status"] != "update":
        raise ValueError("Unknown discovery response")
    with http.open(site_url(base, discovered["manifest_url"])) as response:
        raw = response.read()
    with http.open(site_url(base, discovered["signature_url"])) as response:
        signature = response.read(65)
    return apply_signed_update(base, state, key, output, source, raw, signature)


def apply_signed_update(base, state, key, output, source, raw, signature):
    manifest = verify_manifest(raw, signature, key, state)
    http = build_opener(NoRedirects())
    full = manifest["full"]
    with TemporaryDirectory(dir=output.parent) as scratch:
        staged = Path(scratch) / "result"
        if source is not None and source.is_file() and manifest["kind"] == "resource":
            try:
                import pyxdelta
            except ImportError:
                pyxdelta = None
            chosen = choose_patch(manifest, state.get("resource_version"), digest(source), {"vcdiff"}) if pyxdelta else None
            if chosen:
                patch = Path(scratch) / "patch"
                try:
                    download(http, base, chosen["file"], patch)
                    pyxdelta.decode(str(source), str(patch), str(staged))
                    if matches(staged, full):
                        os.replace(staged, output)
                        return "patch"
                except (OSError, HTTPException, ValueError, RuntimeError):
                    pass
        download(http, base, full, staged)
        os.replace(staged, output)
        return "full"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("base", "public-key", "app-id", "channel", "platform", "architecture", "output"):
        parser.add_argument("--" + argument, required=True)
    parser.add_argument("--build", required=True, type=int)
    parser.add_argument("--resource-version", type=int)
    parser.add_argument("--runtime-version")
    parser.add_argument("--source", type=Path)
    args = parser.parse_args()
    state = {k: v for k, v in vars(args).items() if k in
             ("app_id", "channel", "platform", "architecture", "build", "resource_version", "runtime_version") and v is not None}
    key = serialization.load_pem_public_key(Path(args.public_key).read_bytes())
    print(apply_update(args.base, state, key, Path(args.output), args.source))
