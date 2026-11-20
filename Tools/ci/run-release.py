"""Native Unity release entry for a self-hosted release runner."""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, build_opener
import uuid


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def remote(url):
    if urlsplit(url).scheme != "https":
        raise ValueError("Published content requires an HTTPS player endpoint")
    return build_opener(NoRedirect).open(url, timeout=30)


def verify_origin(root, url, environment):
    # A fresh nonce proves that this write target actually backs the player's endpoint.
    directory = root / environment
    directory.mkdir(exist_ok=True)
    probe = directory / ("origin-probe-" + uuid.uuid4().hex + ".txt")
    value = secrets.token_hex(32).encode()
    try:
        with probe.open("xb") as file:
            file.write(value)
        with remote(f"{url}/{environment}/{probe.name}") as response:
            if response.read(len(value) + 1) != value:
                raise ValueError("Published origin returned a different nonce")
    finally:
        # Windows file servers can retain the read handle briefly after the response.
        for attempt in range(10):
            try:
                probe.unlink(missing_ok=True)
                break
            except PermissionError:
                if attempt == 9:
                    raise
                time.sleep(0.1)


def signed_document(url, public_key):
    with remote(url) as response, remote(url + ".sig") as signature:
        data = response.read(8 * 1024 * 1024 + 1)
        if len(data) > 8 * 1024 * 1024:
            raise ValueError("Oversized signed document")
        sig = base64.b64decode(signature.read(8192).strip(), validate=True)
    with tempfile.TemporaryDirectory() as tmp:
        key = Path(tmp) / "key.pem"
        detached = Path(tmp) / "signature"
        key.write_text(public_key, encoding="ascii")
        detached.write_bytes(sig)
        subprocess.run(["openssl", "dgst", "-sha256", "-verify", str(key), "-signature", str(detached)],
                       input=data, check=True, stdout=subprocess.DEVNULL)
    return json.loads(data)


def verify_public_release(root, base, receipt, public_key):
    scope = "/".join(receipt[k] for k in ("Env", "Platform", "Channel"))
    url = base + "/" + scope
    pointer = signed_document(url + "/current.json", public_key)
    if pointer != receipt:
        raise ValueError("Public pointer differs from the pointer committed by this run")
    path = pointer["ManifestPath"]
    manifest = signed_document(url + "/" + path, public_key)
    if manifest["ManifestId"] != pointer["ReleaseId"] or manifest["KeyId"] != pointer["KeyId"]:
        raise ValueError("Public manifest identity mismatch")
    ledger = json.loads((root / scope / Path(path).parent / "ledger.json").read_bytes())
    prefix = path.rsplit("/", 1)[0] + "/"
    records = [r for r in ledger["Artifacts"] if r["Path"].startswith(prefix)
               and not r["Path"].endswith(("/version.json", "/version.json.sig", "/launch-smoke.json"))]
    # Read a real payload where present, including a bundle for a resource release.
    checks = []
    for group in ("addressables/", "full-packages/", "payloads/"):
        group_files = [r for r in records if group in r["Path"]]
        if group == "addressables/":
            group_files = [r for r in group_files if r["Path"].endswith(".bundle")]
        if group_files:
            checks.append(min(group_files, key=lambda r: r["Size"]))
    if not checks and records:
        checks.append(min(records, key=lambda r: r["Size"]))
    catalog = manifest.get("ResourceCatalog") or {}
    if catalog.get("RelativePath"):
        checks.append({"Path": catalog["RelativePath"], "SHA256": catalog["SHA256"]})
    for record in checks:
        with remote(url + "/" + record["Path"]) as response:
            if hashlib.file_digest(response, "sha256").hexdigest() != record["SHA256"].lower():
                raise ValueError("Public payload differs from ledger: " + record["Path"])


def main():
    args = json.loads(os.environ["RELEASE_INPUTS"])
    kind = args["kind"]
    mode = args["mode"]
    target = args["buildTarget"]
    environment = args["releaseEnv"]
    methods = dict(fullpackage="BuildFullPackage", hotupdate="PublishHotUpdate",
                   rollback="RollbackRelease", promote="PromoteRelease")
    targets = dict(Android=("Android", "Game.apk"), iOS=("iOS", "Xcode"),
                   StandaloneWindows64=("Win64", "Game.exe"), StandaloneLinux64=("Linux64", "Game.x86_64"))
    if environment not in ("dev", "qa", "prod") or mode not in ("publish", "build-only"):
        raise ValueError("Unknown release environment or mode")
    platform, output = targets[target]
    deploy = mode == "publish" or kind in ("rollback", "promote")
    profile = json.loads(Path(f"ReleaseProfiles/{environment}.json").read_bytes())
    base = profile["BaseUrl"].rstrip("/")
    if not os.getenv("FRAMEWORKBASE_MANIFEST_PRIVATE_KEY_XML_BASE64"):
        raise ValueError("RELEASE_E_SIGNING_KEY_MISSING")
    options = ["-releaseMode", mode, "-releaseEnv", environment, "-switchedBy",
               "workflow-" + os.environ["GITHUB_RUN_ID"] + "-" + os.environ["GITHUB_ACTOR"]]
    if deploy:
        configured = os.getenv("RELEASE_UPLOAD_ROOT", "")
        if not configured or not Path(configured).is_absolute():
            raise ValueError("RELEASE_E_STORE_NOT_CONFIGURED")
        root = Path(configured).resolve(strict=True)
        if not root.is_dir() or root.is_relative_to(Path.cwd()) or Path.cwd().is_relative_to(root):
            raise ValueError("Deployment root must be a separate directory outside checkout")
        key = os.environ["RELEASE_PUBLIC_KEY_PEM"].strip()
        if not key:
            raise ValueError("Missing player-facing verification key")
        subprocess.run(["openssl", "pkey", "-pubin", "-noout"], input=key.encode(), check=True)
        verify_origin(root, base, environment)
        options += ["-uploadRoot", str(root)]
    for name in ("appVersion", "resourceVersion", "codeVersion", "publishResource", "publishCode",
                 "grayPercent", "sourceEnv", "sourceReleaseId", "targetReleaseId", "description"):
        value = str(args.get(name, ""))
        if value:
            if value.startswith("-") or "\n" in value or "\r" in value:
                raise ValueError("Invalid release argument: " + name)
            options += ["-" + name, value]
    release_id = uuid.uuid4().hex
    outdir = Path("Builds/Release") / release_id
    outdir.mkdir(parents=True)
    options += ["-releaseId", release_id, "-buildOutput", str((outdir / output).resolve())]
    evidence = Path("Artifacts/ReleaseVerification") / release_id
    evidence.mkdir(parents=True)
    receipt = evidence / "pointer.json"
    env = dict(os.environ, FRAMEWORKBASE_PYTHON=sys.executable, FRAMEWORKBASE_RELEASE_RECEIPT=str(receipt.resolve()))
    log = Path("Logs/ci/workflow-release.log").resolve()
    log.parent.mkdir(parents=True, exist_ok=True)
    log.unlink(missing_ok=True)
    result = subprocess.run([os.environ["UNITY_EDITOR_PATH"], "-batchmode", "-nographics", "-projectPath",
                             str(Path.cwd()), "-buildTarget", platform, "-executeMethod",
                             "Framework.Editor.Release.ReleaseBatchEntry." + methods[kind],
                             "-logFile", str(log), *options], env=env, timeout=6000)
    verdicts = re.findall(r"\[ReleaseBatch\] RELEASE_RESULT exit=(\d+)", log.read_text(encoding="utf-8", errors="replace"))
    if result.returncode or verdicts != ["0"]:
        raise RuntimeError(f"Unity release failed ({result.returncode}, {verdicts}); see {log}")
    if deploy:
        pointer = json.loads(receipt.read_bytes())
        for attempt in range(5):
            try:
                verify_public_release(root, base, pointer, key)
                break
            except (OSError, ValueError, subprocess.CalledProcessError):
                if attempt == 4:
                    raise
                time.sleep(5)
    summary = f"Published and verified {pointer['ReleaseId']} via HTTPS" if deploy else f"Built candidate {release_id}"
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
        print(summary, file=stream)


if __name__ == "__main__":
    main()
