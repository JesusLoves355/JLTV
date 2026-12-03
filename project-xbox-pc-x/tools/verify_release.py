#!/usr/bin/env python3
"""PROJECT XBOX PC X - XSEmu release checker.

Downloads one asset of a GitHub release and verifies its SHA-256 BEFORE anything is unpacked or run.
This tool never executes, installs or unpacks what it downloads.

Checks, in order (every one that applies must pass):
  1. GitHub's own asset digest from the releases API ("digest": "sha256:...").
  2. XSEmu's release manifest (xsemu-manifest.json, schema 1), when the release has one.
  3. Our pinned hash in known_hashes.json, when the tag is pinned there.
  4. The download's size matches what GitHub says.
  5. The zip's entry names are safe (no absolute paths, no "..", no drive letters).

Network rules:
  - Only HTTPS, and only these hosts: api.github.com, github.com, objects.githubusercontent.com,
    release-assets.githubusercontent.com. Redirects to anything else are refused.
  - xsemu.org and every runner host (git.gtahub.st, codeberg.org, files.zortos.me, ...) are refused.

Usage:
  python verify_release.py check                         # latest XSEmu release, launcher zip
  python verify_release.py check --tag v0.4.0 --out downloads
  python verify_release.py file path\\to\\XSEmuLauncher-windows.zip --sha256 <hex>
  python verify_release.py file path\\to\\XSEmuLauncher-windows.zip --tag v0.4.0   # against known_hashes.json

Exit codes: 0 verified, 1 verification failed, 2 usage or network error.
Standard library only; works on Windows, macOS and Linux with Python 3.9+.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path, PurePosixPath, PureWindowsPath

DEFAULT_REPO = "zortos293/XSEmu"
DEFAULT_ASSET = "XSEmuLauncher-windows.zip"
MANIFEST_ASSET = "xsemu-manifest.json"
ALLOWED_HOSTS = frozenset({
    "api.github.com",
    "github.com",
    "objects.githubusercontent.com",
    "release-assets.githubusercontent.com",
})
KNOWN_HASHES = Path(__file__).with_name("known_hashes.json")
USER_AGENT = "project-xbox-pc-x-release-checker"
MAX_ASSET_BYTES = 2 * 1024 * 1024 * 1024  # refuse anything over 2 GiB
MAX_JSON_BYTES = 4 * 1024 * 1024
HEX64 = re.compile(r"^[0-9a-f]{64}$")
REPO_RE = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
TAG_RE = re.compile(r"^[A-Za-z0-9_.+-]+$")


class VerifyError(Exception):
    """A check failed: the file must not be used."""


class FetchError(Exception):
    """The network or GitHub did not give us what we asked for."""


# ---------------------------------------------------------------- network


def check_url(url: str) -> None:
    parts = urllib.parse.urlsplit(url)
    if parts.scheme != "https":
        raise FetchError(f"refusing non-HTTPS URL: {url}")
    host = (parts.hostname or "").lower()
    if host not in ALLOWED_HOSTS:
        raise FetchError(f"refusing host {host!r}: only GitHub release hosts are allowed")


class _AllowlistRedirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401 - urllib API
        check_url(newurl)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


_OPENER = urllib.request.build_opener(_AllowlistRedirects())


def _open(url: str, accept: str):
    check_url(url)
    headers = {"User-Agent": USER_AGENT, "Accept": accept}
    token = os.environ.get("GITHUB_TOKEN")
    if token and urllib.parse.urlsplit(url).hostname == "api.github.com":
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, headers=headers)
    try:
        return _OPENER.open(req, timeout=60)
    except urllib.error.HTTPError as e:
        raise FetchError(f"{url}: HTTP {e.code} {e.reason}") from e
    except urllib.error.URLError as e:
        raise FetchError(f"{url}: {e.reason}") from e


def fetch_json(url: str, accept: str = "application/vnd.github+json"):
    with _open(url, accept) as resp:
        data = resp.read(MAX_JSON_BYTES + 1)
    if len(data) > MAX_JSON_BYTES:
        raise FetchError(f"{url}: response too large")
    try:
        return json.loads(data)
    except ValueError as e:
        raise FetchError(f"{url}: not JSON") from e


def download(url: str, dest: Path, expected_size: int | None) -> str:
    """Stream url into dest and return its SHA-256 hex digest."""
    digest = hashlib.sha256()
    total = 0
    with _open(url, "application/octet-stream") as resp, dest.open("wb") as out:
        while True:
            chunk = resp.read(1 << 20)
            if not chunk:
                break
            total += len(chunk)
            if total > MAX_ASSET_BYTES or (expected_size is not None and total > expected_size):
                raise VerifyError(f"download is larger than expected ({total} bytes so far)")
            digest.update(chunk)
            out.write(chunk)
    if expected_size is not None and total != expected_size:
        raise VerifyError(f"downloaded {total} bytes; GitHub says {expected_size}")
    return digest.hexdigest()


# ---------------------------------------------------------------- checks


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def normalise_hex(value: str, what: str) -> str:
    value = value.strip().lower()
    if value.startswith("sha256:"):
        value = value[len("sha256:"):]
    if not HEX64.match(value):
        raise VerifyError(f"{what} is not a SHA-256 hex digest: {value!r}")
    return value


def load_known_hashes(path: Path = KNOWN_HASHES) -> dict:
    if not path.is_file():
        return {}
    with path.open(encoding="utf-8") as f:
        data = json.load(f)
    return data.get("releases", {})


def pinned_hash(known: dict, repo: str, tag: str, asset: str) -> str | None:
    entry = known.get(f"{repo.lower()}@{tag}", {}).get(asset)
    if entry is None:
        return None
    return normalise_hex(entry["sha256"], f"known_hashes.json entry for {asset}")


def unsafe_zip_entries(path: Path) -> list[str]:
    """Return entry names that could write outside the folder they are unpacked into."""
    bad = []
    try:
        with zipfile.ZipFile(path) as zf:
            for name in zf.namelist():
                posix = PurePosixPath(name.replace("\\", "/"))
                win = PureWindowsPath(name)
                if posix.is_absolute() or win.drive or win.is_absolute() or ".." in posix.parts:
                    bad.append(name)
    except zipfile.BadZipFile as e:
        raise VerifyError(f"{path.name} is not a valid zip: {e}") from e
    return bad


def compare(actual: str, expected: str, source: str) -> str:
    if actual != expected:
        raise VerifyError(f"SHA-256 MISMATCH against {source}:\n    file     {actual}\n    expected {expected}")
    return f"matches {source}"


# ---------------------------------------------------------------- commands


def release_url(repo: str, tag: str) -> str:
    if tag == "latest":
        return f"https://api.github.com/repos/{repo}/releases/latest"
    return f"https://api.github.com/repos/{repo}/releases/tags/{urllib.parse.quote(tag)}"


def find_asset(release: dict, name: str) -> dict:
    for asset in release.get("assets", []):
        if asset.get("name") == name:
            return asset
    names = ", ".join(a.get("name", "?") for a in release.get("assets", [])) or "none"
    raise FetchError(f"release {release.get('tag_name')} has no asset {name!r} (assets: {names})")


def cmd_check(args) -> int:
    repo, asset_name = args.repo, args.asset
    release = fetch_json(release_url(repo, args.tag))
    tag = release.get("tag_name") or args.tag
    if not TAG_RE.match(tag):
        raise FetchError(f"unexpected tag name {tag!r}")
    print(f"Release   {repo} {tag}  (published {release.get('published_at', '?')})")
    if release.get("draft"):
        raise VerifyError("release is a draft")
    asset = find_asset(release, asset_name)
    size = asset.get("size")
    gh_digest = asset.get("digest")
    if not gh_digest:
        raise VerifyError("GitHub gives no digest for this asset; refusing (use 'file --sha256' with a hash you trust)")
    gh_digest = normalise_hex(gh_digest, "GitHub's asset digest")

    manifest_hash = None
    try:
        manifest_asset = find_asset(release, MANIFEST_ASSET)
    except FetchError:
        manifest_asset = None
        print(f"Note      release has no {MANIFEST_ASSET}")
    if manifest_asset is not None:
        manifest = fetch_json(manifest_asset["browser_download_url"], "application/octet-stream")
        entry = manifest.get("launcher", {}) if isinstance(manifest, dict) else {}
        if manifest.get("tag") not in (None, tag):
            raise VerifyError(f"manifest is for tag {manifest.get('tag')!r}, not {tag!r}")
        if entry.get("asset") == asset_name:
            manifest_hash = normalise_hex(entry.get("sha256", ""), "manifest sha256")
            if entry.get("size") not in (None, size):
                raise VerifyError(f"manifest size {entry.get('size')} != GitHub size {size}")

    pinned = pinned_hash(load_known_hashes(), repo, tag, asset_name)

    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)
    final = out_dir / asset_name
    part = out_dir / (asset_name + ".part")
    print(f"Download  {asset['browser_download_url']}  ({size} bytes)")
    try:
        actual = download(asset["browser_download_url"], part, size)
        results = [compare(actual, gh_digest, "GitHub's asset digest")]
        if manifest_hash:
            results.append(compare(actual, manifest_hash, MANIFEST_ASSET))
        if pinned:
            results.append(compare(actual, pinned, "known_hashes.json (our pin)"))
        if asset_name.lower().endswith(".zip"):
            bad = unsafe_zip_entries(part)
            if bad:
                raise VerifyError("zip has unsafe entry names: " + ", ".join(bad[:10]))
            results.append("zip entry names are safe")
    except BaseException:
        part.unlink(missing_ok=True)
        raise
    os.replace(part, final)
    print(f"SHA-256   {actual}")
    for r in results:
        print(f"  OK      {r}")
    if not pinned:
        print("  NOTE    tag not pinned in known_hashes.json; add it after reviewing the release notes")
    print(f"VERIFIED  {final}")
    print("This tool did not unpack or run anything. Read docs/XSEMU_TRACKING.md before you do.")
    return 0


def cmd_file(args) -> int:
    path = Path(args.path)
    if not path.is_file():
        raise FetchError(f"no such file: {path}")
    actual = sha256_file(path)
    print(f"File      {path}")
    print(f"SHA-256   {actual}")
    checked = []
    if args.sha256:
        checked.append(compare(actual, normalise_hex(args.sha256, "--sha256"), "--sha256"))
    if args.tag:
        pinned = pinned_hash(load_known_hashes(), args.repo, args.tag, args.asset or path.name)
        if not pinned:
            raise VerifyError(f"{args.repo}@{args.tag} {args.asset or path.name} is not in known_hashes.json")
        checked.append(compare(actual, pinned, "known_hashes.json (our pin)"))
    if not checked:
        raise FetchError("give --sha256 <hex> or --tag <tag> to compare against")
    if path.suffix.lower() == ".zip":
        bad = unsafe_zip_entries(path)
        if bad:
            raise VerifyError("zip has unsafe entry names: " + ", ".join(bad[:10]))
        checked.append("zip entry names are safe")
    for r in checked:
        print(f"  OK      {r}")
    print("VERIFIED")
    return 0


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="Verify an XSEmu GitHub release asset before use. Never runs it.")
    sub = p.add_subparsers(dest="command", required=True)

    c = sub.add_parser("check", help="download a release asset from GitHub and verify it")
    c.add_argument("--repo", default=DEFAULT_REPO)
    c.add_argument("--tag", default="latest")
    c.add_argument("--asset", default=DEFAULT_ASSET)
    c.add_argument("--out", default="downloads")
    c.set_defaults(func=cmd_check)

    f = sub.add_parser("file", help="verify a file you already have")
    f.add_argument("path")
    f.add_argument("--sha256")
    f.add_argument("--tag", help="compare against known_hashes.json for this tag")
    f.add_argument("--repo", default=DEFAULT_REPO)
    f.add_argument("--asset", help="asset name in known_hashes.json (default: the file's name)")
    f.set_defaults(func=cmd_file)
    return p


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if not REPO_RE.match(args.repo):
        print(f"ERROR     bad --repo {args.repo!r}", file=sys.stderr)
        return 2
    if getattr(args, "tag", None) and not TAG_RE.match(args.tag):
        print(f"ERROR     bad --tag {args.tag!r}", file=sys.stderr)
        return 2
    try:
        return args.func(args)
    except VerifyError as e:
        print(f"FAILED    {e}", file=sys.stderr)
        print("Do NOT unpack or run this file.", file=sys.stderr)
        return 1
    except FetchError as e:
        print(f"ERROR     {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
