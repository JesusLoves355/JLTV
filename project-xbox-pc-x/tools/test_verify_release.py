"""Offline tests for verify_release.py. Run: python -m unittest discover -s tools -p "test_*.py" """

from __future__ import annotations

import hashlib
import io
import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).parent))
import verify_release as vr  # noqa: E402


def make_zip(entries: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, data in entries.items():
            zf.writestr(name, data)
    return buf.getvalue()


class FakeResponse(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()


class FakeGitHub:
    """Serves a release JSON, the asset and the manifest by URL."""

    def __init__(self, asset_bytes: bytes, digest: str | None = None, manifest_sha: str | None = None,
                 size: int | None = None, tag: str = "v9.9.9"):
        sha = hashlib.sha256(asset_bytes).hexdigest()
        self.asset_url = "https://github.com/o/r/releases/download/%s/%s" % (tag, vr.DEFAULT_ASSET)
        self.manifest_url = "https://github.com/o/r/releases/download/%s/%s" % (tag, vr.MANIFEST_ASSET)
        asset = {"name": vr.DEFAULT_ASSET, "size": len(asset_bytes) if size is None else size,
                 "browser_download_url": self.asset_url}
        if digest != "none":
            asset["digest"] = "sha256:" + (digest or sha)
        self.release = {"tag_name": tag, "published_at": "2026-12-02T00:00:00Z", "draft": False,
                        "assets": [asset, {"name": vr.MANIFEST_ASSET, "size": 1,
                                           "browser_download_url": self.manifest_url}]}
        self.manifest = {"schema": 1, "tag": tag, "launcher": {
            "asset": vr.DEFAULT_ASSET, "sha256": manifest_sha or sha, "size": len(asset_bytes)}}
        self.asset_bytes = asset_bytes

    def open(self, url, accept):
        vr.check_url(url)
        if url.startswith("https://api.github.com/"):
            return FakeResponse(json.dumps(self.release).encode())
        if url == self.manifest_url:
            return FakeResponse(json.dumps(self.manifest).encode())
        if url == self.asset_url:
            return FakeResponse(self.asset_bytes)
        raise vr.FetchError("unexpected URL " + url)


class CheckCommand(unittest.TestCase):
    def run_check(self, gh: FakeGitHub, known: dict | None = None):
        out = tempfile.mkdtemp()
        with mock.patch.object(vr, "_open", gh.open), \
                mock.patch.object(vr, "load_known_hashes", return_value=known or {}), \
                mock.patch("sys.stdout", io.StringIO()), mock.patch("sys.stderr", io.StringIO()):
            code = vr.main(["check", "--repo", "o/r", "--out", out])
        return code, Path(out)

    def test_good_release_verifies_and_keeps_file(self):
        data = make_zip({"XSEmuLauncher/bin/XSEmuLauncher.exe": b"MZ"})
        code, out = self.run_check(FakeGitHub(data))
        self.assertEqual(code, 0)
        self.assertEqual((out / vr.DEFAULT_ASSET).read_bytes(), data)

    def test_github_digest_mismatch_fails_and_deletes(self):
        code, out = self.run_check(FakeGitHub(make_zip({"a": b"1"}), digest="0" * 64))
        self.assertEqual(code, 1)
        self.assertEqual(list(out.iterdir()), [])

    def test_manifest_mismatch_fails(self):
        code, out = self.run_check(FakeGitHub(make_zip({"a": b"1"}), manifest_sha="1" * 64))
        self.assertEqual(code, 1)
        self.assertEqual(list(out.iterdir()), [])

    def test_pinned_mismatch_fails(self):
        known = {"o/r@v9.9.9": {vr.DEFAULT_ASSET: {"sha256": "2" * 64}}}
        code, _ = self.run_check(FakeGitHub(make_zip({"a": b"1"})), known)
        self.assertEqual(code, 1)

    def test_missing_digest_is_refused(self):
        code, _ = self.run_check(FakeGitHub(make_zip({"a": b"1"}), digest="none"))
        self.assertEqual(code, 1)

    def test_size_mismatch_fails(self):
        data = make_zip({"a": b"1"})
        code, out = self.run_check(FakeGitHub(data, size=len(data) - 1))
        self.assertEqual(code, 1)
        self.assertEqual(list(out.iterdir()), [])

    def test_path_traversal_zip_fails(self):
        code, out = self.run_check(FakeGitHub(make_zip({"../../evil.exe": b"MZ"})))
        self.assertEqual(code, 1)
        self.assertEqual(list(out.iterdir()), [])


class Urls(unittest.TestCase):
    def test_refuses_other_hosts(self):
        for url in ["https://xsemu.org/downloads/XSEmuLauncher.zip",
                    "https://git.gtahub.st/x", "https://codeberg.org/x", "https://files.zortos.me/x",
                    "https://github.com.evil.example/x"]:
            with self.assertRaises(vr.FetchError, msg=url):
                vr.check_url(url)

    def test_refuses_plain_http(self):
        with self.assertRaises(vr.FetchError):
            vr.check_url("http://github.com/x")

    def test_allows_github(self):
        vr.check_url("https://api.github.com/repos/zortos293/XSEmu/releases/latest")
        vr.check_url("https://release-assets.githubusercontent.com/x")


class FileCommand(unittest.TestCase):
    def test_file_with_matching_and_wrong_hash(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "x.bin"
            p.write_bytes(b"hello")
            good = hashlib.sha256(b"hello").hexdigest()
            with mock.patch("sys.stdout", io.StringIO()), mock.patch("sys.stderr", io.StringIO()):
                self.assertEqual(vr.main(["file", str(p), "--sha256", good]), 0)
                self.assertEqual(vr.main(["file", str(p), "--sha256", "f" * 64]), 1)
                self.assertEqual(vr.main(["file", str(p)]), 2)

    def test_known_hashes_file_is_valid(self):
        known = vr.load_known_hashes()
        self.assertIn("zortos293/xsemu@v0.4.0", known)
        self.assertIsNotNone(vr.pinned_hash(known, "zortos293/XSEmu", "v0.4.0", vr.DEFAULT_ASSET))


if __name__ == "__main__":
    unittest.main()
