# Known limitations (0.7)

- **GTA VI has not been tested and doesn't run.** No official XSEmu release contains the execution Core: v0.4.0 is launcher-only. The app therefore shows CORE NOT RELEASED and the GTA VI Lab shows NOT SUPPORTED. That will stay true until a release containing `xsemu-core.exe` is installed and a real gameplay test with evidence is recorded.
- **The Core adapters are unverified.**
  - The control-pipe protocol (`docs/launcher-protocol.md` in XSEmu) was written for the removed legacy Core. XSEmu says the new Core takes it over.
  - `CoreSession`, `CoreConfiguration` and the protocol parser are built to that document and tested against a simulated Core. They have never talked to a real one.
  - XSEmu documents no game-less `run` mode, so the initialization diagnostic needs a game folder.
- **`xsemu-core inspect` output** isn't documented, so it's shown as plain text and never interpreted.
- **Game inspection** can't prove that a folder is complete. Xbox packages carry no readable file list without decryption, which this app will never do.
- **Some readings aren't available:**
  - CPU temperature: Windows doesn't expose it without vendor tools or admin rights.
  - GPU load and temperature on non-NVIDIA GPUs: the app uses nvidia-smi only.
- **Input:** the app doesn't inject controller input into the Core. The Core reads devices itself through GameInput, as XSEmu's architecture describes.
- **Windows testing:** the Windows-only features were run on one PC: the user's Acer Nitro V 16S, Windows 11 build 26300, RTX 5060 Laptop GPU plus Radeon 780M.
  - Other GPUs, other Windows builds and a connected controller are untested.
  - Each feature's status is in `test-results/WINDOWS_RESULTS.md` in the release.
- **The exe is unsigned**, so SmartScreen warns once.
