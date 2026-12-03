# XSEmu: compatibility and release tracking

Last reviewed: **2026-12-03**, against `zortos293/XSEmu` `main` at commit `30c5f4c` and release **v0.4.0**.

> **GTA VI status in PROJECT XBOX PC X: NOT TESTED.**
> We have not run it. Nothing in this project may say GTA VI works until a test in
> `testenv/reports/` shows it did, on our hardware, with a legally obtained copy.

## 1. Release tracker

| Version | Date | What ships | Can it run a game by itself? | Launcher zip SHA-256 (GitHub) | Our status |
|---|---|---|---|---|---|
| v0.4.0 | 2026-12-02 | Launcher only. The bundled Core was removed. | No. Every game goes through a third-party runner. | `fbbe0bd80bc1c29bf3fdc4e1dd96cae61d75cf09209f6d5863e45b007bf8fb6f` | Pinned in `tools/known_hashes.json`. Not downloaded or run. |
| v0.3.0 | before 2026-12-02 | Launcher + old Cores | Yes, old Cores (XCL-based and VIctory-NVIDIA import) | not pinned | Old Cores are removed upstream. Not used. |
| 0.1.0-pre.1 | — | Launcher + old Core | Yes | not pinned | The only build upstream reports GTA VI results for. Not used. |
| new XSEmu Core | in development | `core/` in the repo, not in any release yet | Not released | — | **This is what we wait for.** |

How to update this table: run `python tools/verify_release.py check --tag <new tag>`, read
`docs/releases/<tag>.md` in the XSEmu repo, then add a row and a pin in `tools/known_hashes.json`.

**Never use the zip from xsemu.org.** On 2026-12-03 it was `XSEmuLauncher.zip`, SHA-256
`1c9ec045c154c6f5a77fdfc3a3dac59270db0d37d5b21778053587a07f0bb19e`. That doesn't match the GitHub v0.4.0
asset. The website also still describes a bundled Core that v0.4.0 no longer ships, and its footer says
its content was checked against v0.2.0.

## 2. GTA VI compatibility

| Source | Build | Hardware | Result | Verified by us? |
|---|---|---|---|---|
| xsemu.org/gta-6 | 0.1.0-pre.1 (old Core, now removed) | RTX 3080 (one PC) | "Reaches the game world, but the world renders unlit and many effects are missing or wrong." The process used over 11 GB of RAM. | No |
| XSEmu README | v0.4.0 | — | "this repository makes no compatibility claims for any title." | — |
| Third-party runners | various | various | Not tracked. We don't use them (see section 5). | — |
| PROJECT XBOX PC X | — | RTX 5060 Laptop, 32 GB | **Not tested** | — |

Upstream status in one line: GTA VI has reached its game world once, unplayable, on a build that no
longer exists. The new Core has not yet run any title publicly.

## 3. Repository inspection

- **Repository:** https://github.com/zortos293/XSEmu. Shallow clone of `main` on 2026-12-03, 623 files.
- **Licence:** GPL-3.0-or-later (full GPLv3 text in `LICENSE`). Third-party code is listed with its licence
  in `THIRD_PARTY.md`.
- **Layout:**
  - `launcher/`: the Qt 6 / C++ desktop app (library, runners, saves, settings, self-update).
  - `core/`: the new Core, Rust 2024, a Cargo workspace of 14 crates, about 88k lines of Rust.
  - `scripts/`: release packaging and runner pinning, in Python.
  - `docs/`: the launcher protocol, save formats and Core architecture.
  - `tools/sgdb-proxy/`: a cover-art proxy.
- **History:** XSEmu started from XCL, then imported VIctory-NVIDIA. Both old Cores were deleted on
  2026-12-02. Git history keeps them (`987651c` is the last commit with both).

## 4. Architecture of the new XSEmu Core (being rebuilt)

Source: `docs/core/ARCHITECTURE.md` in the XSEmu repo.

- **What it is:** a translation layer, not a CPU emulator. Both machines are x64, so the title's own code
  runs natively. The Core supplies the console's OS, memory, graphics (D3D12.X → D3D12), shaders, audio,
  input and storage on top of Windows. It works like Wine, not like a classic emulator.
- **Process model:** a separate `xsemu-core.exe` draws into a child window of the launcher. The two talk
  JSON lines over a named pipe (`docs/launcher-protocol.md`), and F3 opens a troubleshooting overlay.
- **Modules (one crate each):**
  - `loader`: PE mapping, relocations, TLS, imports
  - `kernel`: threads, sync, console system modules, import binding
  - `memory`: address space, write tracking, VRAM budget
  - `gpu`: D3D12.X to D3D12, GPU packet decoding, formats, presentation
  - `shader`: console GFX10 shader binaries to DXIL, async pipeline caches
  - `audio`: XMA2/Opus, xapu
  - `input`: GameInput
  - `storage`: package filesystem, BCPack, DirectStorage
  - `telemetry`, `overlay`, `settings`, `shell`, `harness`
- **Design rule:** "It never contains code for one title: no addresses, hashes, offsets or byte patterns of a
  specific game." The old Core's GTA VI-specific patches are gone.
- **Reference PC:** "16 GB of RAM and an 8 GB card. NVIDIA (the user's RTX 3080) comes first." That's
  close to our laptop's budget (section 3 of `HARDWARE.md`).
- **Progress, per the architecture doc:**
  - Phase 1 is built: telemetry, overlay, settings, harness.
  - Phase 2 is built: loader, package reader, `inspect`, crash handler.
  - Phases 3, 4 and 5 are under way: kernel imports and threads, memory tracking, GPU packets.
  - Phase 7 has started: GameInput, DirectStorage, audio.
  - The repo shows no released Core build and no published title result.
- **Built-in sandbox (planned/partly built):** the Core withholds process creation, registry writes and
  file paths outside the package and a sandbox folder, before title code runs. Runners have no such
  layer.

## 5. Security review

| # | Finding | Risk | What we do |
|---|---|---|---|
| S1 | The xsemu.org download doesn't match the GitHub release hash | High | GitHub releases only, checked with `tools/verify_release.py`. That tool refuses xsemu.org. |
| S2 | Release binaries are unsigned (SmartScreen warns) | Medium | Check the hash first. A hash match proves the file is what GitHub published, not that it's safe. |
| S3 | Self-update checks SHA-256 against `xsemu-manifest.json` from the same release (`launcher/src/core/UpdateService.cpp:539`) | Low/Medium | That proves integrity, not authorship. A compromised GitHub account could publish both. Our tool adds a third source we control: the pin in `known_hashes.json`. |
| S4 | Runners "run title code natively on your PC and are not a security sandbox" (README) | High | **We don't download, build or run any runner.** |
| S5 | Several runners come from DMCA-blocked GitHub repos re-hosted on `git.gtahub.st`, plus `files.zortos.me` and Codeberg | High (unverified hosts, legal risk) | Our tool refuses those hosts. Not used. |
| S6 | The new Core downloads `bcpack-tables.bin` at run time (only with `storage.bcpack_tables = fetch`). The file holds format constants taken from the console's decompressor and isn't covered by XSEmu's licence. | Legal grey | Not used. Leave that setting off when the Core ships. |
| S7 | The launcher can install toolchains (Git, Rust, VS build tools) for runners | Medium | Not used, since we use no runners. |
| S8 | The XSEmu project and README are clear: no keys, firmware, dumps or decryption, and "Use XSEmu only with titles that you own and have unpacked yourself" | — | We follow the same rule, and stricter (see `README.md`, Legal). |

## 6. What PROJECT XBOX PC X can legitimately use

| Component | Licence | How we could use it | Decision |
|---|---|---|---|
| XSEmu Launcher (release zip) | GPL-3.0-or-later | Run as a separate program after verification. No licence duties for us. | **Yes**, once the new Core ships. |
| New XSEmu Core (`xsemu-core.exe`) | GPL-3.0-or-later | Run as a separate program, or driven by our own front end over `docs/launcher-protocol.md` (`--host-hwnd`, `--control-pipe`, JSON lines) | **Yes**, when released. Driving it over the protocol is separate-program use. |
| Launcher protocol spec | GPL-3.0 repo docs | Implementing a protocol from its description doesn't copy code | **Yes**, if we build our own front end. |
| `xsemu-core inspect <game folder>` | GPL-3.0 | Prints a package's identity, executable, imports and the imports the Core can't answer yet. Doesn't run title code. | **Yes**: the safest first test on a legally obtained game folder. |
| Copying XSEmu source into our repo | GPL-3.0-or-later | Allowed only if PROJECT XBOX PC X is then licensed GPL-3.0-or-later, keeps notices, and publishes source when distributed | **Not now.** Our tools are written from scratch, so we stay free to choose a licence. |
| Third-party runners | various | — | **No** (S4, S5, user rule 8) |
| Game files, keys, firmware, dumps | Microsoft/Rockstar copyright | — | **Never** in this repo, and we don't help obtain them |

## 7. Watch list

- New releases: https://github.com/zortos293/XSEmu/releases. Read `docs/releases/<tag>.md` for "Core".
- The Core's progress: the "as built" sections of `docs/core/ARCHITECTURE.md`.
- Any first published title result from the new Core.
