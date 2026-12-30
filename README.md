# G-Helper by Astra Neon

Public fork of [seerge/g-helper](https://github.com/seerge/g-helper) customized for **ASUS TUF Gaming F15 FX507ZV4**, **Aula F75 (2.4 GHz)**, and **Attack Shark X3 (2.4 GHz / USB)**.

> All credit for the original G-Helper goes to [seerge](https://github.com/seerge) and its contributors. See [docs/README.md](docs/README.md) for upstream documentation.

## What's added in this fork

### 1. Fast DXGI Split-Screen Ambient Engine
- Replaces the legacy 300 ms GDI `StretchBlt` + `GetPixel` loop with native **DXGI Desktop Duplication + D3D11 compute-shader downsampling** (zero new NuGet packages, zero-alloc GDI fallback).
- Decoupled background hardware writer threads with **dt-based exponential smoothing**, high-resolution `CreateWaitableTimerExW` pacing, RGB deadband, and **EC/ACPI breather** (`>= 5 ms`).
- **TUF FX507ZV4 measured speeds** (`ATKACPI` RAM-only `0xB4`):
  - Slow: ~16.6 Hz · Normal: ~30.0 Hz · Fast: **~43.0 Hz** (up from 3.3 Hz stock)
  - DXGI capture latency: **~0.7–0.9 ms** on both NVIDIA RTX 4060 and Intel Iris Xe.
- **Split-screen routing** via `QueryDisplayConfig`:
  - Laptop keyboard Ambient always tracks the **internal display** (`INTERNAL` / `DISPLAYPORT_EMBEDDED`).
  - External **Aula F75** Ambient tracks the **primary display** (`Screen.PrimaryScreen`).
  - When both resolve to the same screen, one shared DXGI stream feeds both independent writers.

### 2. Aula F75 Peripheral Integration (`VID_3554&PID_FA09`)
- Native 20-byte `0x13` HID transport (`UsagePage 0xFF02`, `Usage 0x0002`, `HidD_SetNumInputBuffers(128)`).
- Live **battery percentage & charging status** (`0x4A`, sleep-friendly polling + immediate repaint after read).
- Full onboard configuration (`0x44`/`0x04` read-modify-write with `5A-A5` check, key-release guard, and echo ACK verification) + custom RGB palettes (`0x49`/`0x09`):
  - Off + all 16 hardware effects, brightness `0–9`, speed, 7 presets + Multicolor + custom RGB
  - Wireless sleep timer (`1–20 min` / `Never`), Side LED, Knob mode, OS mode, Win key lock
- Three **RAM-only** live Ambient modes (`0x88`, zero flash/EEPROM writes) with 360–380 ms keepalive and automatic sleep pause:
  - **Ambient (Primary Screen)** — 1-zone solid (`sub = 2`)
  - **Ambient 15 Zones (5×3)** — fixed 2D grid (`sub = 1`, 140 B / 10 chunks)
  - **Ambient 80-Key (Per-Key Smart)** — all 80 keys with median-cut quantization (`sub = 1`, ≤ 154 B / ≤ 11 chunks)

### 3. Attack Shark X3 Peripheral Integration (`VID_1D57&PID_FA60` / `FA61`)
- **Passive-only battery & sleep monitoring** via `MI_02&COL03` (`03-10-40-<awake>-<level>`) — zero background radio polling.
- On-demand `0xA0` mailbox readback (**only when opening settings or clicking Refresh** — never in the background, avoiding shared 2.4 GHz radio freezes).
- Full settings UI with explicit **Apply** (`0x0C → 0x04 → 0x05 → 0x06 → 0x08`, preserving button mappings and verifying readback):
  - 6 DPI stages (`50–26000`, step `50`) with enable toggles & LED colors
  - Polling rate (`125 / 250 / 500 / 1000 Hz`)
  - Lift-Off Distance (`1 / 2 mm`), Motion Sync, Angle Snapping, Ripple Control
  - Button debounce (`2–50 ms`), Sleep timer (`30 s – 30 min`), Deep sleep (`1–60 min`)

### 4. Window Branding
- Main window title updated to **G-Helper by Astra Neon**.

## Build

Requires **.NET 10 SDK** on Windows:

```powershell
dotnet publish app\GHelper.csproj -p:PublishProfile=FolderProfile -p:GITHUB_ACTIONS=true
```
