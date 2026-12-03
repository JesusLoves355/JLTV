# Test environment

A repeatable, safe way to test XSEmu on our laptop once the new Core is released.

## Folder layout (on the Windows laptop)

```
project-xbox-pc-x\
  downloads\          verified release zips (git-ignored)
  xsemu\              unpacked, verified XSEmu (git-ignored)
  testenv\
    check_system.ps1  read-only hardware/OS check
    reports\          one report per test run (committed)
    REPORT_TEMPLATE.md
```

Game folders are **never** put inside this repository. Keep them on another drive or folder and point
XSEmu at them. `.gitignore` also blocks common game, key and dump file types as a safety net.

## Ground rules

1. Only XSEmu from its **GitHub release**, verified with `tools/verify_release.py`. Never from xsemu.org.
2. **No third-party runners**: no Darner, VIctory forks, Whiplash, SandBar, Mandy, etc. Wait for the official
   XSEmu Core.
3. Only a game copy obtained legally. This project does not decrypt packages, does not bypass DRM, and
   does not include or link game files, keys, firmware or dumps.
4. A game "works" only when a report in `reports/` says so, with evidence (screenshots/video, logs, version).

## Steps for a test run

1. **System check:**
   `powershell -ExecutionPolicy Bypass -File testenv\check_system.ps1`.
   Copy the key values into `docs/HARDWARE.md`.
2. **Get and verify XSEmu:**
   `python tools\verify_release.py check --out downloads`.
   Stop if it prints `FAILED`.
3. **Read the release notes** of that tag. Continue only if they say an XSEmu Core ships.
4. **Unpack** `downloads\XSEmuLauncher-windows.zip` into `xsemu\`.
5. **Optional: a restore point or backup** before the first run. Title code runs natively on the PC.
6. **Inspect before running.** If the release includes `xsemu-core.exe`, run
   `xsemu-core inspect "<game folder>"` first. It reads the package and lists imports the Core can't answer
   yet, without running any game code. Save its output with the report.
7. **Run.** Start the launcher, add the game folder, choose **XSEmu Core** (never a runner), launch.
8. **Record:**
   - F3 opens the Core's overlay (FPS, RAM/VRAM, bottleneck). Screenshot it.
   - Fill in a copy of `REPORT_TEMPLATE.md` as `reports/<date>-<game>-<xsemu version>.md`.
9. **Update** the GTA VI row in `docs/XSEMU_TRACKING.md` with the **actual** result only.

## Result levels (use exactly these words)

| Level | Meaning |
|---|---|
| Not tested | No run yet |
| Fails to start | Error or crash before any picture |
| Boots | Shows logos/menus |
| In-game (broken) | Reaches the game world with major visual or logic faults |
| Playable | Can play missions with minor issues |
| Works | No known issues |
