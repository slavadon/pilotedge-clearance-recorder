# PilotEdge Clearance Recorder (GMA 1347 Digital Clearance Recorder)

A lightweight, zero-dependency Windows system-tray utility that brings the real-world **Garmin G1000 / GMA 1347 Digital Clearance Recorder and Player** (`PLAY` button) to **PilotEdge** — with **no virtual audio cables**, automatic PilotEdge headset routing, and native integration with the **MSFS 2020 / MSFS 2024 virtual cockpit `PLAY` button**, **RealSimGear audio panels**, **global hotkeys**, **yoke/joystick buttons**, and **Stream Deck / SPAD.neXt / Axis & Ohs / MobiFlight**.

---

## Features

- **Zero-Setup Audio Capture (WASAPI Per-Process Loopback):** Uses native Windows 10 (Build 20348+) / Windows 11 per-process loopback to capture **only** `PilotEdge.PilotClient.exe` audio. Engine sounds, cockpit ambiance, Discord, and Windows alerts are never recorded — no Voicemeeter or Virtual Audio Cable required.
- **Automatic PilotEdge Headset Output:** Automatically reads your configured headset playback device from PilotEdge's `Config.xml` (without ever reading credentials) and replays clearances straight into your headset, with an optional manual output device override and replay volume slider.
- **Authentic Garmin GMA 1347 Behavior:**
  - **Time-based 2.5-minute (150 s) FIFO memory-block ring buffer** (configurable) — stores each incoming ATC transmission as a separate sequential memory block and automatically overwrites the oldest block(s) once 2.5 minutes of active audio is reached.
  - **250 ms pre-roll ring buffer** so the first syllable of ATC's call is never clipped.
  - **Press `PLAY` once (idle):** Replays the latest recorded memory block.
  - **Press `PLAY` once (while playing):** Immediately stops playback.
  - **Double-press `PLAY` within 0.5 s (while playing):** Steps backward to play the preceding memory block (repeat to backtrack further through older transmissions). *(Optional single-press step-back mode is also available in Settings.)*
  - **Press `MKR/MUTE` (while playing):** Immediately stops playback.
  - **Instant Live-RX Suppression:** The moment a live ATC transmission breaks squelch, replay halts immediately (~15–20 ms) so live ATC is never talked over, and the new live call is recorded seamlessly as the latest block.
- **Works with Any Setup (4 Trigger Sources):**
  1. **MSFS 2020 & MSFS 2024 Virtual Cockpit `PLAY` & `MKR/MUTE` Buttons** (via SimConnect Input Events `AS1000_MID_Play` / `AS1000_MID_MKR` — **no Community mod required!**).
  2. **RealSimGear GMA-Addon & GMA 350** (ready-to-use `CommandMapping.ini` overrides included).
  3. **Global Keyboard Hotkey & Joystick/Yoke Button** (works in any aircraft or simulator — steam-gauge C172, X-Plane, P3D, MSFS).
  4. **Local HTTP API (`http://127.0.0.1:8742`)** for Stream Deck, SPAD.neXt, Axis & Ohs, MobiFlight, or custom scripts.
- **Configurable Target Process:** Defaults to `PilotEdge.PilotClient.exe`, and can be pointed at any voice client (e.g., `vPilot` for VATSIM) in Settings.

---

## Requirements

- **Windows 10 (Build 20348 / 21H2 or newer) or Windows 11 (64-bit)**
- **.NET Framework 4.8** (pre-installed on Windows 10/11)
- **PilotEdge Pilot Client** (or any voice client configured in Settings)

---

## Quick Start

1. Download **`PilotEdgeClearanceRecorder.exe`** from the [Releases](../../releases) page (or build it yourself with `.\build.ps1`).
2. Run **`PilotEdgeClearanceRecorder.exe`** (pass `--show` to open the monitor window immediately, or double-click the system-tray icon).
3. **Test it immediately:** Click **Add Test Clip** in the monitor window, then press **`PLAY`** (in MSFS cockpit, on your RealSimGear panel, via `Ctrl+Alt+P`, or the window's **PLAY Latest** button) to verify audio plays into your PilotEdge headset.

### Tray Icon Status Colors
| Color | Meaning |
|---|---|
| Grey | Waiting for `PilotEdge.PilotClient.exe` |
| Blue | Monitoring PilotEdge (idle) |
| Red | Actively recording an incoming transmission |
| Green (Play triangle) | Replaying a recorded clearance |

---

## Trigger Setup Guides

### 1. MSFS 2020 & MSFS 2024 Virtual Cockpit `PLAY` Button (Automatic)
No Community mod or aircraft edits are needed! The app auto-detects MSFS's `SimConnect.dll` and hooks `AS1000_MID_Play` and `AS1000_MID_MKR` on stock G1000 aircraft (C172, Baron G58, G36, C208B, DA40NG, DA62, SR22, etc.).
- Click **`PLAY`** in the virtual cockpit to replay / stop / double-click to step back.
- Click **`MKR/MUTE`** during replay to stop immediately.
- For third-party aircraft with different B-event names, add them under **Settings & Triggers → MSFS PLAY Input Events**.

### 2. RealSimGear GMA-Addon (GMA 1347) & GMA 350
Ready-to-copy user override files are included in `docs/realsimgear/`:
- [CommandMapping-GMA-Addon.ini](docs/realsimgear/CommandMapping-GMA-Addon.ini)
- [CommandMapping-GMA350.ini](docs/realsimgear/CommandMapping-GMA350.ini)

Steps:
1. Open `%LOCALAPPDATA%\RealSimGear MSFS Device Interface\CommandMapping.ini`.
2. Paste the full `[RealSimGear-GMA-Addon#5]` (or `[RealSimGear-GMA350#5]`) section from `docs/realsimgear/`. *(RealSimGear replaces the entire section when overridden, so keep the rest of the section intact.)*
3. Restart **RealSimGear MSFS Device Interface**.

The mapped line:
```ini
BTN_PLAY-=RADIO_VOR4_IDENT_DISABLE
```
uses a harmless built-in MSFS audio-ident-disable SimConnect event (no aircraft in MSFS has a 4th VOR receiver, and RealSimGear's parser natively supports standard underscore K-events) — so your physical RealSimGear `PLAY` button works in **every MSFS 2020/2024 aircraft** (G1000, steam-gauge, third-party, or airliner).

### 3. Stream Deck / SPAD.neXt / Axis & Ohs / MobiFlight
- **SimConnect:** Fire `B:AS1000_MID_Play_Push` or custom client event `PilotEdge.ClearancePlay` / `PilotEdge.ClearanceStop`.
- **Local HTTP API (zero admin rights required):**
  - `GET http://127.0.0.1:8742/play`
  - `GET http://127.0.0.1:8742/prev`
  - `GET http://127.0.0.1:8742/stop`
  - `GET http://127.0.0.1:8742/clear`
  - `GET http://127.0.0.1:8742/status` (returns JSON with `playing`, `recording`, `blocks`, `storedSeconds`, `levelDb`)

### 4. Global Keyboard Hotkey & Joystick / Yoke Button
Open **Settings & Triggers** to configure a global hotkey (default **`Ctrl+Alt+P`**) or click **Detect...** next to **Joystick / Yoke Trigger** and press any yoke/stick button. Works with any simulator (MSFS, X-Plane, P3D).

---

## Building from Source & Testing

No Visual Studio or .NET SDK installation is required — the project compiles directly using Windows' built-in .NET Framework 4.8 C# compiler (`csc.exe`):

```powershell
# Compile dist\PilotEdgeClearanceRecorder.exe (x64)
.\build.ps1

# Run automated unit tests for the GMA 1347 clearance recorder engine
.\scripts\run-tests.ps1
```

---

## License

MIT License — see [LICENSE](LICENSE).
