# PROJECT XBOX PC X

**Goal:** run the actual Xbox Series X version of GTA VI on Windows through XSEmu, an open-source Xbox Series
X|S → Windows translation layer (GPL-3.0-or-later, https://github.com/zortos293/XSEmu).

## Status (2026-12-03)

| | |
|---|---|
| GTA VI on our laptop | **Not tested** |
| XSEmu latest release | v0.4.0: launcher only. The Core that runs games is being rebuilt and is not released. |
| Best upstream GTA VI result | Reached the game world, unlit and broken, on old build 0.1.0-pre.1 (RTX 3080). That build is gone. |
| Our hardware | RTX 5060 Laptop (8 GB) + 32 GB RAM: fits the new Core's 8 GB / 16 GB design target |
| Blocker | Software: waiting for the new XSEmu Core release |

## The app (v0.5)

`app/` is **PROJECT XBOX PC X**, a Windows desktop app (.NET 8 + Avalonia). It covers XSEmu releases, the Core
tracker, GTA VI compatibility, hardware checks, the game library, downloads, diagnostics and settings.
See `CHANGELOG.md`.

- **Run:** `ProjectXboxPcX.exe` from the release zip. It is self-contained, so nothing else needs installing.
- **Build:** install the .NET 8 SDK, then:

```powershell
cd project-xbox-pc-x\app
dotnet test
dotnet publish src\XboxPcX.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

- **Data:** stored in `%LOCALAPPDATA%\ProjectXboxPcX` (settings, logs, crashes, backups).
- **Controller:** LB/RB switch sections, A selects, B goes back.

## What's here

| Path | What |
|---|---|
| `app/` | The Windows desktop app (source and tests) |
| `docs/XSEMU_TRACKING.md` | Release tracker, GTA VI compatibility, repo/licence/architecture review, security review, what we can legally use |
| `docs/HARDWARE.md` | Our laptop against XSEmu's requirements |
| `tools/verify_release.py` | Downloads an XSEmu GitHub release asset and checks its SHA-256 against GitHub's digest, the release manifest and our pin. Never runs anything. |
| `tools/known_hashes.json` | Our pinned release hashes |
| `testenv/` | Read-only Windows system check, test procedure, report template, reports |

## Quick start (Windows, Python 3.9+)

```powershell
cd project-xbox-pc-x
powershell -ExecutionPolicy Bypass -File testenv\check_system.ps1
python tools\verify_release.py check --out downloads
python -m unittest discover -s tools -p "test_*.py"
```

## Rules

1. Never claim a game works without a report in `testenv/reports/` proving it.
2. XSEmu only from GitHub releases, hash-verified. Never from xsemu.org (its zip doesn't match GitHub).
3. No third-party runners. We wait for the official XSEmu Core.
4. No game files, keys, firmware, dumps or decryption tools in this repo, and no help obtaining them.
   XSEmu itself "does not decrypt packages and does not bypass DRM". Use only a legally obtained copy.
   Unpacking an encrypted Series X package generally means circumventing its protection, which is illegal
   in many countries (for example, DMCA §1201 in the US) even for a copy you own.

## Licence

The tools here are original code, not copied from XSEmu. If we ever copy XSEmu source in, this project must
become GPL-3.0-or-later (see `docs/XSEMU_TRACKING.md`, section 6).
