# Probe (read only)

From the repository root:

    dotnet build -c Release
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe list
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe dry-run
    src\TryxControl.Probe\bin\Release\net8.0-windows\TryxControl.Probe.exe run [--close-kanali] [--timeout 3000] [--verbose]

Guarantees:
- Driver unchanged: `usbprint.sys`, interface `GUID_DEVINTERFACE_USBPRINT`, CreateFile/ReadFile/WriteFile only (no IOCTL).
- `Protos/tryx_wire_probe.proto` declares only requests 100, 101 and 102 (checked by a unit test).
- Refuses to start while KANALI, UDB.exe, Screen.exe, TryxMiddleware.exe or a flashing tool is running.
- Exclusive open (share mode 0) and mutex `Global\TryxControl.UsbDeviceOwner`.
- An asynchronous bulk IN read is always pending, re-armed at once (20 to 200 ms after an empty read).
- Stops immediately on an unexpected response, bytes outside a frame, a protobuf or Win32 error, a partial write or a timeout.
- Ctrl+C cancels pending I/O, closes the handle and checks that the device is still present.
- Log `logs/probe-<date>.log` (hex of every USB chunk and frame) and report `logs/probe-<date>.json`.

Frames sent (checked by tests):

    DeviceInformationQuery    54 52 59 58 0B 00 00 00 0A 02 08 01 A2 06 04 0A 02 4E 41
    SystemConfigurationQuery  54 52 59 58 0B 00 00 00 0A 02 08 01 B2 06 04 0A 02 4E 41
    DeviceAuthenticationQuery 54 52 59 58 09 00 00 00 0A 02 08 01 AA 06 02 08 01

## `--close-kanali`

`run --close-kanali` closes KANALI before the test:

1. Lists `KANALI.exe`, `Screen.exe`, `TryxMiddleware.exe`, `UDB.exe` and flashing tools (`usb_dl`, `fwupdate`, `rkdeveloptool`, `upgrade_tool`).
2. **A flashing tool stops everything and no process is touched**: interrupting a flash can brick the display.
3. Closes processes that have a window with `CloseMainWindow()` and waits up to 5 s for the others to follow.
4. If any remain, lists them and asks for explicit confirmation (type `OUI`) before `Kill()`. Anything else, or a non-interactive console, means no.
5. Searches again; any process still or newly running stops the test.

Then these checks run in order, stopping at the first failure:

| Guard | Check | Exit code |
|---|---|---|
| 0 | `--close-kanali` succeeded | 6 (2 for a flashing tool) |
| 1 | no KANALI, bridge or flashing process running | 2 |
| 2 | exactly one RK PANO present | 3 |
| 3 | TRYX Control lock free | 2 |
| 4 | handle opened exclusively, before any transfer | 5 |

If KANALI runs with higher privileges than the terminal, Windows blocks closing it. Probe says so and stops: use an
administrator terminal, or quit KANALI from its tray icon.

Exit codes of the USB step: 0 success, 4 unexpected response, 5 USB error, 130 Ctrl+C.

## Transport notes

- `StartReceiving()` waits until the first `ReadFile` is really pending in the driver; `Write()` refuses to send while no read is armed.
- `Dispose()` never throws; the original error is logged before the handle is closed.
- Each response is matched to its request's `track_id` (0 for the three bootstrap requests, as the protocol requires).
- The real transport is tested without USB: an asynchronous Windows named pipe stands in for the display.
