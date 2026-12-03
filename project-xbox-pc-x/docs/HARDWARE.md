# Hardware compatibility: our test laptop

## 1. The machine

| Part | Spec | Source |
|---|---|---|
| GPU | NVIDIA GeForce RTX 5060 Laptop GPU (Blackwell), 8 GB GDDR7 | owner |
| RAM | 32 GB | owner |
| CPU | **unknown**: fill in from `testenv/check_system.ps1` | — |
| Windows build | **unknown**: fill in | — |
| Resizable BAR | **unknown**: depends on the laptop's BIOS; the check script reads it | — |
| Free disk | **unknown** | — |

Run `powershell -ExecutionPolicy Bypass -File testenv\check_system.ps1` and paste the result here.

## 2. Against XSEmu's requirements

| Requirement | Where it comes from | RTX 5060 Laptop / 32 GB | Result |
|---|---|---|---|
| Windows 10/11 x64 | XSEmu README | to check | likely PASS |
| Direct3D 12, Shader Model 6.6, mesh shaders | xsemu.org | Blackwell supports SM 6.6+ and mesh shaders | PASS (on paper) |
| New Core reference PC: 16 GB RAM, 8 GB VRAM | `docs/core/ARCHITECTURE.md` | 32 GB RAM, 8 GB VRAM | PASS: matches the VRAM target exactly, double the RAM |
| More than 11 GB RAM used by GTA VI (old Core) | xsemu.org/gta-6 | 32 GB | PASS |
| 32 GB RAM + Windows 11 24H2 + RTX 30+ + ReBAR (GPU upload heaps) | v0.4.0 notes, for one runner's memory model | 32 GB, RTX 50. Windows build and ReBAR unknown | Maybe. Only relevant if the new Core adopts that model. |
| Tested GPU | xsemu.org | Only an RTX 3080 (10 GB) was ever tested | Ours is untested |

## 3. Can this laptop realistically run GTA VI?

- **Hardware: probably enough, once the software works.** The new Core is designed for an 8 GB card and
  16 GB of RAM, which is our class of machine. 8 GB of VRAM is the tight spot, so expect lower texture
  settings and resolution than an RTX 3080 can manage.
- **Laptop factors:**
  - The laptop's power limit (TGP) changes performance a lot between models.
  - Run plugged in.
  - Force XSEmu onto the RTX GPU (Windows Graphics settings, "High performance"). Otherwise hybrid
    graphics may pick the integrated GPU.
  - Watch thermals.
- **Software: not yet.** No current XSEmu release can run GTA VI by itself (v0.4.0 is launcher-only), and the
  only GTA VI result ever reported was unplayable. **Today the blocker is software, not this laptop.**

## 4. To fill in after the first test

| Date | XSEmu version | Driver | Settings | Result | Avg FPS | Peak RAM | Peak VRAM | Report |
|---|---|---|---|---|---|---|---|---|
| — | — | — | — | not tested | — | — | — | — |
