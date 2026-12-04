# Changelog

## 0.7.0, "Operation: Core Ready" (2026-12-03)

Everything from 0.5.1 is kept. The app now has 16 pages, grouped as XSEmu Core, This PC and App.

### Core readiness

- **Eight statuses:** CORE NOT RELEASED / DETECTED / DOWNLOADING / VERIFYING / READY / INSTALLED / INCOMPATIBLE / ERROR.
- **How the Core is detected:** only from `xsemu-core.exe` in a release zip's file list, read with HTTP Range requests and no download, or from a verified install.
  - A manifest `core` entry is now ignored, as XSEmu's own launcher does. **This fixes 0.5, which counted it.**
- **What CORE READY requires:**
  - the Core came from a SHA-256-verified release you confirmed
  - every recorded file is present and unchanged
  - `xsemu-core.exe` is an x64 program (checked in its PE header)
  - the Core dependencies are met
- **What never counts:** an installed launcher, or an unverified `xsemu-core.exe`.
- **Release checks:**
  - Version ordering follows XSEmu (`0.1.1-pre.1` > `0.1.0`).
  - A newer manifest schema is reported as incompatible.
  - Missing checksums are reported.
- **Install history** is kept in `data/install-history.json`.
- **Core dependency check:** Windows x64, build 26100+, SM 6.6 + mesh shaders, `d3d12`/`GameInput`/`xaudio2_9` DLLs, 16 GB RAM, commit headroom and disk space.

### Release response

- The app re-checks GitHub every 6 hours while it's open (configurable), and reports each new release once:
  - **contains the Core:** you get a banner and a toast
  - **launcher only:** you get an explanation
  - **incompatible:** you get a warning
- A download still needs your click, the install still needs your confirmation, and nothing downloaded runs by itself.

### Integration framework (built to XSEmu's documented interfaces)

- **Control-pipe protocol:** every documented message and command, plus a named-pipe server.
- **`CoreSession`:**
  - runs `run --control-pipe … <game folder>`
  - stops with `stop`, then kills the process tree after 5 s
  - treats a missing `exit` line as a crash
  - writes per-session logs to `logs/core-sessions`
- **Settings file:** `core-settings.toml`, validated against the schema the Core publishes.
- **Input and audio adapters:** GameInput and XAudio2 checks.
- **Module map:** shows what works now, what waits for the Core, and what is a placeholder.
- **Core initialization diagnostic:** only when CORE READY, and only after you confirm.
- **Unverified:** the protocol was written for the removed legacy Core. Until a Core ships, these adapters have only been tested against a simulated Core.

### Game Inspection

- **Statuses:** NOT INSTALLED / FOLDER FOUND / INSPECTION REQUIRED / INCOMPLETE / UNSUPPORTED FORMAT / READY FOR CORE TESTING / TESTED.
- **What it checks:**
  - the config
  - the named executables (present, not empty, x64)
  - encrypted packages
  - a baseline with change detection
- It explains what it can't check. No decryption.

### GTA VI Compatibility Lab

- **13 categories**, with statuses NOT TESTED / NOT AVAILABLE / BLOCKED / IN DEVELOPMENT / PASSED / FAILED / PARTIALLY WORKING.
- **Chronological records**, each with the app, XSEmu and Core versions, the hardware, errors, logs and evidence (with its SHA-256).
- **Hardware and Windows** are measured automatically, and Core availability comes from the readiness check.
- **The Core categories stay BLOCKED until CORE READY.**
- **PLAYABLE needs a gameplay PASS with evidence on a verified Core.**
- 0.5 test reports are migrated once.

### Diagnostics

- **Graphics:**
  - every adapter's dedicated and shared memory and its DXGI budget and usage
  - Windows' high-performance GPU order, and the GPU XSEmu should use
  - a one-click High-performance preference for XSEmu
  - a Direct3D 12 self-test
- **CPU & Memory:**
  - architecture and emulation check, AVX2, cores and threads
  - installed, visible and available RAM, commit and virtual memory
  - a safe allocation test and storage
- **Controllers:**
  - 4 XInput slots: buttons, sticks with dead zones, triggers, battery, vibration
  - A/B swap and Y invert for the app, a reconnection log, and a keyboard and mouse test
- **Audio:** WASAPI devices, mix format, 44.1/48/96 kHz support, latency, a test tone and device-change events.
- **Performance:**
  - CPU, RAM, commit, GPU load, temperature and VRAM (nvidia-smi), storage, and this app's memory and CPU
  - 1 hour of history, with CSV export
  - frame rate only from the Core's own stats
- **Headless self-test:** `--self-test [folder]` runs every Windows-dependent check without a window.

### Tests

- **158 automated tests**, up from 62:
  - 151 pass on Linux
  - 7 are Windows-only: they're skipped on Linux, never counted as passed there, and run on Windows
  - details are in `test-results/`
- **Run on Windows** (the user's Acer Nitro V 16S, Windows 11 build 26300, 2026-12-03):
  - The first run had 148 of 150 tests pass, and the `--self-test` exited with code 0.
  - After the fixes below, all 151 tests passed there, with none skipped.
- **Fixed during this release:**
  - The settings validator rejected whole-number setting values.
  - Windows: the Core session log stayed locked after a session ended. It's now closed when the session ends, and it can be read while the Core runs. *(Found on Windows.)*
  - Windows: tests wrote "High performance" entries into the real Windows graphics settings. They now use a scratch registry key, and a guard test checks this. *(Found on Windows.)*
  - The settings test depended on the PC's hardware. *(Found on Windows.)*
  - A session could miss the Core's last messages:
    - **Before:** it waited a fixed 100 ms after the Core exited.
    - **Now:** it reads the control pipe until it closes, and gives a just-exited Core's connection 1 s to complete.
    - **Test:** a new test fails without this fix.
- **Hardware report fixes**, from the laptop's report:
  - The Windows software renderer is no longer listed as a GPU.
  - The ray tracing tier is shown by name ("Tier 1.2", not "12").
  - The feature level check now asks for 12_2.
  - VRAM shows the card's total from nvidia-smi next to what Windows can use.
  - "Recommended" no longer appears twice in the heading.

## 0.5.1 (2026-12-03)

- **Adjusts to the PC it runs on.** The Hardware page has a new "Adjusted for this PC" card:
  - **Tier:** RECOMMENDED / MINIMUM / BELOW MINIMUM.
  - **16 GB RAM minimum:** game launches are refused below 16 GB of RAM, and before the first hardware scan. Windows hides a little RAM, so a 16 GB PC showing 15.3 GB still counts.
  - **Graphics card:** on PCs with more than one graphics card (for example Radeon 780M plus RTX 5060), XSEmu is set to Windows' "High performance" graphics so it runs on the card with the most video memory. This is the per-user Settings > Display > Graphics setting. It needs no admin rights, and is applied at install and before each launch.
  - **Memory mode:** "16 GB mode" (memory models that need 32 GB are unavailable) or "Full (32 GB)".
  - **App animations:** turned off on weaker PCs to leave the CPU and GPU free.
  - **Limits:** what the hardware can't make up for (VRAM under 8 GB, no Shader Model 6.6 or mesh shaders, under 8 cores, no AVX2, Resizable BAR off, low disk space).
  - The app can't make a game need less than it does; this card says so.
- **Settings:** "Adjust to this PC automatically" (on by default).
- **Hardware report:** `--hardware-report [folder]` writes the hardware report, now including the adjustments, without opening a window.
- **Tests:** 62 automated tests, up from 51.

## 0.5.0, "The Next Generation" (2026-12-03)

The first desktop app: **PROJECT XBOX PC X.exe**, a Windows program (.NET 8 + Avalonia) that replaces the
command-line-only workflow. Everything from 0.4 (`tools/`, `docs/`, `testenv/`) is kept and still works.

### New: the Windows app (`app/`)

- **Interface:** full-screen dark Xbox-style UI with green accents; F11 or Esc toggles full screen.
  - Startup loading screen with progress. Toast notifications. Confirmation dialogs.
  - Animated page transitions and card entrances, with a setting to turn them off.
- **Navigation:**
  - Mouse.
  - Keyboard: Ctrl+1…8 switch sections; Tab, arrows and Enter.
  - Xbox controller through XInput: LB/RB switch sections, D-pad or left stick moves, A selects, B goes back or cancels, View toggles full screen.
- **Home:** the GTA VI status, the XSEmu Core status, the requirement score, library and download counts, the next step, and the safety rules the app enforces.
- **Game Library:**
  - Scans folders you choose for unpacked Xbox Series X|S games and reads `MicrosoftGame.config` (name, publisher, version, title ID, executable, logo).
  - Cover art, search, filter, status, per-game launch options and notes, and Inspect (`xsemu-core inspect`).
  - Encrypted `.xvc` packages are recognised but marked unusable. GTA VI is always listed and tracked.
  - Launch goes **only** through the official XSEmu Core, after an integrity check and your confirmation.
- **XSEmu:**
  - Reads official releases from github.com/zortos293/XSEmu: current vs latest version, release notes, assets with GitHub's SHA-256.
  - Detects whether a release ships the Core (from the release manifest's `core` entry, or `xsemu-core.exe` in a verified install).
  - Tracks the Core rebuild: its status line, the phases built, and recent `core/` commits.
  - Install details, an integrity check of every executable against install-time hashes, opening the launcher (with a runner warning while there is no Core), and uninstall.
- **GTA VI Compatibility:**
  - Statuses: NOT TESTED / NOT SUPPORTED / IN DEVELOPMENT / PARTIALLY WORKING / PLAYABLE / VERIFIED.
  - Shows the overall status, whether the Core can run games, and whether GTA VI was tested on this PC.
  - Graphics, memory, CPU and GPU checks; sourced known problems; and test reports you file.
  - **PLAYABLE needs a report with an evidence file (hashed), a verified install and notes.**
  - **VERIFIED needs two PLAYABLE reports on different days.**
  - Reports from third-party runners are refused.
- **Hardware:**
  - CPU (cores, threads, AVX2, AVX-512 and more), RAM, drives, Windows version and build.
  - GPU through DXGI and Direct3D 12: VRAM, driver, feature level, Shader Model, mesh shader and ray-tracing tiers, GPU upload heaps, Resizable BAR through nvidia-smi.
  - A 100-point requirement checklist where every point names its source. Undetected values score 0 and show "Unknown". It is **not** a performance estimate.
  - Compares what is detected with your described laptop (Acer Nitro V 16S, RTX 5060 Laptop, 32 GB, Windows 11).
  - Dependency checks with fix links. JSON and text export.
- **Downloads:**
  - Only assets of official XSEmu GitHub releases that have a GitHub SHA-256.
  - Progress, resume after failure (HTTP Range), size and SHA-256 verification (a mismatch deletes the file), and a zip path-safety check.
  - History, and install from a verified zip.
  - Game packages, keys, firmware and ISO files are refused.
- **System Diagnostics:**
  - A 9-step self-test, a live structured log with a level filter, and a crash report viewer.
  - Export a diagnostic bundle zip.
- **Settings:**
  - Saved automatically, with an atomic write and a `.bak` copy.
  - A corrupt settings file is quarantined and restored from backup.
  - Folders, the release cache, and the repository (reset to official).
  - Configuration backup and restore zips, and reset to defaults.

### Security

- **Network:** an HTTPS allowlist of GitHub hosts only, checked again on every redirect.
  - xsemu.org, gtahub, files.zortos.me and codeberg runner mirrors are blocked by name.
  - A `GITHUB_TOKEN` is sent only to api.github.com.
- **Nothing downloaded runs automatically.** XSEmu runs only from an install made from a hash-verified zip, re-hashed before each start, after a confirmation.
- **Zips and game folders:** zip entries with `..`, absolute paths or drive letters are rejected. Game-config paths can't leave the game folder. The XML parser forbids DTDs.
- **Data and crashes:** settings, history, library and reports are JSON in `%LOCALAPPDATA%\ProjectXboxPcX`. Crashes are written to `crashes\`, and an unclean exit is reported on the next start.

### Tests

- 51 automated tests (xUnit):
  - storage recovery, backups, host blocking and redirects, GitHub parsing with offline cache fallback, the manifest's Core detection
  - parsing of the real XSEmu `ARCHITECTURE.md`
  - download verify, mismatch and resume; install, tamper detection and unsafe zips
  - game-config parsing and library scan; compatibility rules (never PLAYABLE without evidence)
  - score weights; NVIDIA driver versions
- Headless UI tests that render every section, then run the download → verify → confirm → install flow, check that the GTA VI form rejects an evidence-less PLAYABLE, and start offline without crashing.
- 0.4's Python tests: 12 passed.

### Fixed during this release

- Page content no longer runs off the right edge: the ScrollViewer padding wasn't subtracted when measuring, so it moved to the content.
- A finished download is announced once.
- Controller polling no longer runs on non-Windows systems.
- The backup file name no longer collides when two backups are made in the same second.
- `.gitignore` no longer hides `XSEmu/` and `Downloads/` source folders on case-insensitive Windows clones.

### Not done / limits

- **GTA VI has not been tested.** No released XSEmu build includes the Core, so no official XSEmu can run games. The app shows NOT SUPPORTED until a Core ships, and NOT TESTED after that until you file a real report.
- The Windows-only probes (WMI, Direct3D 12, registry, nvidia-smi, XInput) were built for Windows but run here only on Linux, where they report "Unknown". They need a first run on the laptop.
- Opening the launcher and launching or inspecting games are wired up but can't be exercised without Windows and a Core.
- The exe is unsigned, so SmartScreen will warn once.
