# TRYX Control

A lightweight Windows app for the display of the **TRYX PANORAMA 240** AIO cooler, without the original software (KANALI).

> **Unofficial project**, not affiliated with TRYX. Tested on a single unit: PANORAMA 240 (USB `391A:1011`), firmware 2.0.6, Windows 11. Use at your own risk.

![The TRYX Control window](docs/images/window.png)

## Features

- Send your own pictures, GIFs and videos, with a preview of the exact framing
- Pick media already stored on the display
- Set the brightness, turn the display off and on
- Show up to three readings: processor, graphics card and its temperature (NVIDIA), memory, date and time
- Restore the settings found on the first connection
- Start with Windows and stay near the clock
- English and French, following the Windows language

<img src="docs/images/tray.png" width="300" alt="The panel near the clock">

## Install

1. Install the [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0).
2. Download the zip from the [latest release](../../releases/latest) and extract it.
3. To send your own media, get a Windows build of [ffmpeg](https://ffmpeg.org/download.html) with libx264 and put `ffmpeg.exe` (with its DLLs, if any) in the `ffmpeg` folder. It is not included. If KANALI is installed, its copy is used instead.
4. Close KANALI, then run `TryxControl.exe`. Only one program can talk to the display at a time.

The app is not signed, so Windows may show a SmartScreen warning.

## Safety

- No driver to install: it uses the one Windows provides (`usbprint.sys`).
- The code contains no firmware update command.
- Every setting is read back from the display after it is sent. Existing media is never overwritten.

## Known limits

- Media cannot be deleted from the display.
- Processor temperature is not offered, because reading it requires a kernel driver.
- No Windows or Discord notifications.
- The test display has sometimes disconnected in a loop, with KANALI too. The cause is unknown; the app then waits longer between attempts.
- Playing several media in rotation is not offered: it can freeze the display on firmware 2.0.6.

## Build

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish src/TryxControl.App -c Release -o dist -p:PublishReadyToRun=true
dotnet test
```

- `src/TryxControl.App`: the interface (WPF)
- `src/TryxControl.Core`: protocol and USB session
- `src/TryxControl.Cli`: `tryxctl`, the command line tool
- `src/TryxControl.Probe`: read-only diagnostic tool (its messages are in French)

Set `TRYXCONTROL_LANG` to `en` or `fr` to force a language. More details in [docs/application.md](docs/application.md) and [docs/stage1-probe.md](docs/stage1-probe.md).

## Credits

The display protocol was documented by [DXVSI/Tryx-Linux-GUI](https://github.com/DXVSI/Tryx-Linux-GUI) (MIT). The code of TRYX Control is written separately.

TRYX, PANORAMA and KANALI are trademarks of their respective owners.

## License

[MIT](LICENSE)
