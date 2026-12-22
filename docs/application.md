# TRYX Control — application (stage 3 onward)

## Projects

| Project | Role |
|---|---|
| `src/TryxControl.Probe` | Hardware validation tool for stages 1 and 2 (read-only + Ping). Unchanged by the app. |
| `src/TryxControl.Core` | Library: `TryxDevice` (one USB session), `TryxSession` (keepalive, reconnection, work queue), `OverlayBuilder`, `DeviceGuard`. Reuses the Probe transport/codec/log **as source**, unchanged. |
| `src/TryxControl.Cli` (`tryxctl.exe`) | One-command validation on hardware: `info`, `read`, `test-brightness`, `brightness`, `play`, `restore`. |
| `src/TryxControl.App` (`TryxControl.exe`) | Tray application (WPF, light UI). Published to `dist/TryxControl.exe`. |
| `tests/TryxControl.Core.Tests` | In-memory fake PANORAMA: frames, track ids, read-modify-write, readback, refusals, reconnection, overlay. |

## What the app sends

| When | Request | Expected |
|---|---|---|
| Connection | DeviceInformation 100, SystemConfiguration 102, DeviceAuth 101 — same bytes as stage 1 (track 0) | 500 / 502 / 501 |
| Every 2 s | Ping 10 "hello?", untracked — same bytes as stage 2 | Pong "Hey!" (optional) |
| Connection | MediaCatalog 103, UserConfiguration 104 (tracked, random non-zero track id) | 503 / 504 |
| Setting change | 104 read → modified copy → UserConfiguration 200 → empty OverlayLayout 201 (activation) → 104 readback must match | 600 Acknowledgement, readback |
| Overlay on | OverlayLayout 201 (tracked), then every 1 s MetricBatch 300 (headerless), Ping alternating with an untracked OverlayLayout "lease" | optional |

**Never sent:** firmware, file transfer (400-402), file removal (403), media read (406). These bodies do not exist in
`tryx_wire.proto`, so the app cannot serialise them.

## Safety rules kept

- Driver unchanged (`usbprint.sys`), no WinUSB/libusb/Zadig, no firmware tool.
- The session never starts while KANALI, Screen, TryxMiddleware, UDB or a flash tool runs (it waits).
- One owner: `Global\TryxControl.UsbDeviceOwner` mutex (shared with the Probe and `tryxctl`).
- Writes are read-modify-write of the device's own configuration, validated (brightness 0-100, rotations, safe media
  names from the device catalog), skipped when unchanged, verified by readback.
- First connection saves the original configuration to `%LOCALAPPDATA%\TryxControl\backups\original-<serial>.json`;
  "Restaurer la configuration d'origine" writes it back.
- Overlay refused by the display ⇒ overlay switched off, no reconnection loop.
- Any USB fault ⇒ session closed, reconnection after 5 s; after 3 sessions shorter than 30 s, one try per 60 s.
- Loop/Shuffle not offered: with still images they can freeze firmware v2.0.6 until power-off (DXVSI issue #37).

## Not done yet (needs a separate, validated step)

- **Sending your own image / GIF / video** to the display: requires the file-transfer commands (400-402) and an
  H.264 2240×1080 encoder. Not enabled: a wrong transfer writes to the display's storage.
- CPU temperature: Windows needs a kernel driver to read it; TRYX Control does not install one.
- Windows / Discord notifications on the display.

## Logs

- App: `%LOCALAPPDATA%\TryxControl\logs\app-*.log` (every frame in hex, kept 3 days).
- `tryxctl`: `logs\tryxctl-<command>-<time>.log` and `logs\backup-userconfig-<time>.json` in the repository.

## Known display fault: reboot loop

The display sometimes leaves USB and reboots in a loop, about 5.6 s after each connection. KANALI's own `udb_*.log`
files record 120 such drops on 11-14 December 2026, before TRYX Control existed. Also seen on 17 December with this
project (first drop 5.5 s after a brightness write; later drops with Ping only) and with no host software at all.
Cause unknown (firmware, cable/header or power). Brightness is not established as the cause: 100 % ran 5 min without fault.
On 22 December, 9 setting changes from the app were acknowledged and verified without a drop.

`TryxControl.exe --render <backup.json> <out.png>` renders the window without touching the device.

## Interface (1.5)

Colours and cube come from `icon/`: cube black window, lid grey objects, cross red controls (dark window, at the user's request). The cube is the status light (red cross = connected, lid open = working). GIF/video previews are
896x432 clips cached in `thumbs`, decoded by ffmpeg only while the window has the focus (last frame kept otherwise).
The light around the preview is one static gradient, coloured once per picture from its average. Publish with `-p:PublishReadyToRun=true`.
Reference cost while a GIF plays: about 12 % of one core including ffmpeg, 121 MB private. Motion follows the Windows animation setting.

## Own media (1.1)

- `MediaConverter`: ffmpeg (own copy in `dist/ffmpeg`, else KANALI's) to raw H.264 2240x1080, yuv420p, 30 fps, veryfast, CRF 23.
  Still pictures become a 60 s clip. Limit 200 MB; a longer result is refused, never shortened.
- `TryxDevice.SendMedia`: begin 400 / chunk 401 (256 KiB) / end 402 (type `media`, checksum 0), one track id, status 800-802 must be OK
  at each step, then the file must be listed in the catalog. Names are always new; existing files are never replaced.
- Source of the sequence: DXVSI v2.5.3. Tested against the simulated display only until the first real transfer.
- No deletion from the application (403 not implemented): files stay on the display.
- `TryxControl.exe --convert <source> fill|fit <out.h264>` converts without touching the device.
