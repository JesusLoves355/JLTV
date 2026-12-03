# Diagnostics in 0.7

Every value on these pages is measured on your PC, and anything that can't be measured is shown as "not available". Nothing is estimated, and nothing in this app runs a game.

## Pages

| Page | What it reads | Notes |
|---|---|---|
| Core Readiness | GitHub releases, the file list of each release zip (HTTP Range, no download), your XSEmu installs, the Core dependencies | Shows the 8 Core statuses. **CORE READY** needs a verified, complete, x64 Core with its dependencies met. |
| Game Inspection | `MicrosoftGame.config`, the files it names, and a baseline of every file (size and date; SHA-256 for executables) | Can't tell whether a folder is a complete copy of the original package. |
| GTA VI Lab | Lab records and app measurements | Has 13 categories. The Core categories stay **BLOCKED** until CORE READY. |
| Graphics | DXGI (memory, budgets, Windows' high-performance GPU order) and Direct3D 12 | Includes a GPU self-test: a device, a queue, 2 × 64 MB buffers, a GPU copy and a fence. |
| CPU & Memory | GlobalMemoryStatusEx, GetPerformanceInfo, WMI | Includes an allocation test that always leaves 2 GB free. |
| Controllers | XInput 1.4, all 4 slots: buttons, sticks, triggers, battery, vibration | The mapping applies to this app's navigation only. Games read controllers through GameInput. |
| Audio | WASAPI: devices, mix format, 44.1/48/96 kHz shared-mode support, device periods | Includes a 0.6 s test tone and device-change events. |
| Performance | CPU% (GetSystemTimes), RAM and commit, nvidia-smi (GPU load, temperature, VRAM), this app's memory and CPU | Frame rate only from the Core's `stats` messages. History is kept for 1 hour and can be exported as CSV. |

## Headless checks (no window)

```
ProjectXboxPcX.exe --hardware-report [folder]
ProjectXboxPcX.exe --self-test [folder]
```

`--self-test` runs every Windows-dependent diagnostic: hardware, memory, CPU sampler, a 1 GB allocation, DXGI, the Direct3D 12 self-test, WASAPI, XInput, nvidia-smi, the GitHub release check and the Core readiness evaluation.

It writes `self-test-<time>.txt` and `.json`. The exit code is 0 when nothing failed and 1 otherwise. It starts no XSEmu program and downloads nothing.

## Files

These are under `%LOCALAPPDATA%\ProjectXboxPcX`:

- `logs\app-*.log`: the app log
- `logs\core-sessions\`: one log per Core session, including every control-pipe message
- `crashes\`: crash reports
- `performance\`: CSV exports
- `data\install-history.json`, `data\lab-tests.json`, `data\game-inspections.json`
