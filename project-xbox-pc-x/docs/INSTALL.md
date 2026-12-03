# Installing PROJECT XBOX PC X 0.7

## Requirements

- Windows 10 or 11, 64-bit (x64). Windows 11 24H2 (build 26100) or newer is recommended for XSEmu's GPU upload heaps.
- 16 GB of RAM or more. Game launches are refused below 16 GB.
- A Direct3D 12 GPU with Shader Model 6.6 and mesh shaders, if you want to run games once the XSEmu Core ships.

The app itself is self-contained: you don't need to install .NET.

## Fresh install

1. Extract `PROJECT_XBOX_PC_X_v0.7.zip` to a folder, for example `C:\Games\ProjectXboxPcX`.
2. Optionally, check the download: in PowerShell, `Get-FileHash .\bin\ProjectXboxPcX.exe -Algorithm SHA256`. Compare the result with `SHA256SUMS.txt`.
3. Run `bin\ProjectXboxPcX.exe`.
4. The exe isn't code-signed, so Windows SmartScreen may warn once. Choose **More info**, then **Run anyway**.

## Upgrading from 0.5.x

Replace the old exe with the new one. Nothing else needs to move.

Your data stays in `%LOCALAPPDATA%\ProjectXboxPcX`: settings, library, downloads, XSEmu installs and test reports. On first start, 0.7 does three things:

- **New settings:** any it doesn't find get their default values, and your existing settings are kept.
- **Test reports:** your 0.5 GTA VI reports are copied once into the GTA VI Lab's Gameplay category. The old `data\test-reports.json` is left untouched.
- **XSEmu release:** the latest release is checked again under the stricter 0.7 rules. The Core is detected only from `xsemu-core.exe` inside a release zip, never from a manifest entry.

To go back to 0.5, run the old exe. It ignores the files that 0.7 adds.

## Uninstall

Delete the app folder and `%LOCALAPPDATA%\ProjectXboxPcX`.

The app also sets a per-user graphics preference for the XSEmu executables. To remove it, go to Settings > System > Display > Graphics and remove those entries.
