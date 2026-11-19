"""Regression for the public release gate using a locally trusted HTTPS origin."""
import base64
import contextlib
import functools
import hashlib
import http.server
import importlib.util
import json
import os
from pathlib import Path
import ssl
import subprocess
import tempfile
import threading
import unittest
from unittest.mock import Mock, patch
import uuid


spec = importlib.util.spec_from_file_location("release", Path(__file__).with_name("run-release.py"))
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)
smoke_spec = importlib.util.spec_from_file_location("smoke", Path(__file__).with_name("smoke-player.py"))
smoke = importlib.util.module_from_spec(smoke_spec)
smoke_spec.loader.exec_module(smoke)


class Handler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *args):
        pass


class ReleaseDeliveryTest(unittest.TestCase):
    def test_candidate_smoke_accepts_only_this_build_and_launch(self):
        guid = uuid.uuid4()
        exited = Mock()
        exited.poll.return_value = 0
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "player.log"
            log.write_text(f"FRAMEWORKBASE_LAUNCH {uuid.uuid4()} old LF_OK True\n")
            with self.assertRaisesRegex(RuntimeError, "exited"):
                smoke.wait_for_launch(log, guid, exited)
            log.write_text(f"FRAMEWORKBASE_LAUNCH {guid} stale LF_OK True\nbarrier\n"
                           f"FRAMEWORKBASE_LAUNCH {guid} fresh LF_FAILED False\n")
            with self.assertRaisesRegex(RuntimeError, "LF_FAILED"):
                smoke.wait_for_launch(log, guid, exited, barrier="barrier")
            log.write_text(f"FRAMEWORKBASE_LAUNCH {guid} fresh LF_OK True\n")
            self.assertEqual("fresh", smoke.wait_for_launch(log, guid, exited))

    def test_origin_pointer_signature_and_payload(self):
        with tempfile.TemporaryDirectory() as tmp, contextlib.ExitStack() as stack:
            directory = Path(tmp)
            origin = directory / "public"
            origin.mkdir()
            key = directory / "private.pem"
            cert = directory / "crt.pem"
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                            "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
                            "-keyout", str(key), "-out", str(cert)], check=True, stderr=subprocess.DEVNULL)
            public_key = subprocess.check_output(["openssl", "pkey", "-in", str(key), "-pubout"], text=True)
            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=origin))
            tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            tls.load_cert_chain(cert, key)
            server.socket = tls.wrap_socket(server.socket, server_side=True)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            stack.callback(server.server_close)
            stack.callback(server.shutdown)
            stack.enter_context(patch.dict(os.environ, SSL_CERT_FILE=str(cert), NO_PROXY="localhost"))
            url = f"https://localhost:{server.server_port}"
            release.verify_origin(origin, url, "qa")
            with self.assertRaises(OSError):
                release.verify_origin(directory, url, "qa")

            channel = origin / "qa/android/default"
            relative = "releases/1/demo/"
            path = channel / relative
            (path / "addressables").mkdir(parents=True)
            bundle = path / "addressables/demo.bundle"
            bundle.write_bytes(b"published bundle")
            ledger = {"Artifacts": [{"Path": relative + "addressables/demo.bundle", "Size": bundle.stat().st_size,
                                     "SHA256": hashlib.sha256(bundle.read_bytes()).hexdigest()}]}
            (path / "ledger.json").write_text(json.dumps(ledger))
            pointer = dict(Env="qa", Platform="android", Channel="default", ReleaseId="demo",
                           KeyId="qa", ManifestPath=relative + "version.json")
            for filename, document in ((channel / "current.json", pointer),
                                       (path / "version.json", dict(KeyId="qa", ManifestId="demo"))):
                data = json.dumps(document).encode()
                filename.write_bytes(data)
                signature = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", str(key)], input=data)
                Path(str(filename) + ".sig").write_bytes(base64.b64encode(signature))
            release.verify_public_release(origin, url, pointer, public_key)
            with self.assertRaises(ValueError):
                release.verify_public_release(origin, url, dict(pointer, ReleaseId="other"), public_key)
            bundle.write_bytes(b"incomplete upload")
            with self.assertRaisesRegex(ValueError, "payload"):
                release.verify_public_release(origin, url, pointer, public_key)
            (path / "version.json").write_text("{}")
            with self.assertRaises(subprocess.CalledProcessError):
                release.verify_public_release(origin, url, pointer, public_key)


if __name__ == "__main__":
    unittest.main()
