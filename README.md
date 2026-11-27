# USB Announcer

A tiny Windows tray app that pops up a short, non-intrusive toast next to the taskbar whenever a USB device (or, optionally, other removable hardware) is connected or disconnected, with the details you actually want to know.

Single C# file, no dependencies, no installer. Builds with the compiler that ships with Windows.

## Screenshots
<img width="385" height="261" alt="explorer_nGRuTJ6MGT" src="https://github.com/user-attachments/assets/583c9832-7750-49db-9e3a-de9c68c3b80d" />
<img width="380" height="147" alt="explorer_7PrDc99qij" src="https://github.com/user-attachments/assets/99426934-0824-4d93-991d-e45b53419cbb" />
<img width="390" height="148" alt="explorer_bpJtpO4z9w" src="https://github.com/user-attachments/assets/90034851-f0c2-4750-b125-d87ffab61a88" />
<img width="388" height="144" alt="Wt1xNeu1LS" src="https://github.com/user-attachments/assets/79266da0-5677-4bfb-91fb-f6393cf4a101" />

<img width="1071" height="509" alt="UsbAnnouncer_IN0jX3O3uT" src="https://github.com/user-attachments/assets/92304520-b8cf-4580-ba67-d2fdee736a25" />


## Features

- **Toast on connect / disconnect**: name, VID and PID of the device. Never steals focus, never shows in the taskbar or Alt-Tab, click-through, and skipped while a fullscreen game/presentation is active or the session is locked (still logged).
- **USB link speed**: the speed the port actually negotiated (USB 1.1 / 2.0 / 3.0 / 3.1), and whether the device or port could do more.
- **COM port**: serial devices (FTDI, CH340, Prolific, Arduino, ...) show which `COMx` they were given.
- **Filesystem and capacity**: for drives, each mounted volume as `E:  exFAT  ·  120 GB of 954 GB used`. Sticks whose volume mounts late (typical for FAT32) show up on the toast as soon as they are ready.
- **Drive health in %**: SMART-based, for NVMe and SATA SSDs/HDDs (see [Drive health](#drive-health)).
- **Known-device labels**: give a VID/PID your own name (`★ My Arduino`). Unknown devices get a *"New device · first time seen"* note.
- **History window** (double-click the tray icon): the last 24 h of events with all of the above, plus settings. Older entries are removed automatically.
- **Start with Windows** option (tray menu or history window).

## Download

Grab `UsbAnnouncer.exe` from the [Releases](../../releases) page, or from the latest successful run under [Actions](../../actions) (artifact **UsbAnnouncer**). Put it somewhere permanent (the autostart entry points to where the exe lives) and run it.

## Usage

Right-click the tray icon:

| Item | What it does |
|---|---|
| History and settings… | Opens the history window (also: double-click the icon) |
| Hide during fullscreen apps | Skip toasts while a fullscreen app / presentation is running |
| Also non-USB removable devices | Also announce non-USB devices that Windows flags as removable |
| Start with Windows | Adds / removes the autostart entry (`HKCU\...\Run`) |
| Run as administrator (SATA drive health) | Relaunch elevated at start, see [Drive health](#drive-health) |
| Open event log | `%LocalAppData%\UsbAnnouncer\events.log` |

In the history window you can set how long a toast stays (0 = no popups), toggle autostart, clear the history, and name the selected device.

## Drive health

SMART has no official "health percentage", so it is estimated:

- **NVMe**: `100 - "percentage used"` from the NVMe SMART log; critical warnings force *Bad*.
- **SATA SSD**: the vendor's wear / life-left attribute (231, 233, 177, 202, 169).
- **HDD** (or SSD without such an attribute): reallocation / spin-retry attributes scaled to their failure thresholds, capped when there are reallocated, pending or uncorrectable sectors.
- A pre-fail attribute at or below its threshold is always *Bad*.
- Labels: **Good** ≥ 70 %, **Caution** 30-69 %, **Bad** < 30 %.

Limitations:

- **NVMe health works without administrator rights.** Reading SMART of **SATA** SSDs/HDDs needs them (same as CrystalDiskInfo).
- The app itself always runs as a normal user, so it always starts. The tray option **Run as administrator (SATA drive health)** makes it relaunch itself elevated at startup. If that is declined or not possible (no admin account, UAC prompt cancelled, ...), it just keeps running unelevated and shows no health for SATA drives. Everything else is unaffected.
- That option defaults to *on* only if UAC is set to *elevate without prompting* (then it is invisible), otherwise to *off* so you are not asked at every login. Windows will not start an elevated program from autostart without a prompt, which is why it is opt-in.
- USB enclosures only work if their bridge chip passes SMART through. Drives that cannot be read (this includes plain USB flash sticks, which have no SMART) show no health line.

## Build from source

Needs nothing but Windows (.NET Framework 4.x is part of it):

```
build.cmd
```

This runs the built-in `csc.exe` and produces `UsbAnnouncer.exe`. GitHub Actions does the same on every push (`.github/workflows/build.yml`); pushing a tag such as `v1.0.0` also publishes a release with the exe attached.

## Debug switches

| Command | Output |
|---|---|
| `UsbAnnouncer.exe --list` | Everything the enumerator sees, with speed, COM port, storage and health diagnostics |
| `UsbAnnouncer.exe --smart [file]` | SMART health and volumes of every physical drive (give a file name when running elevated) |
| `UsbAnnouncer.exe --render out.png` | Renders sample toasts and the history window to PNG |
| `UsbAnnouncer.exe --demo` | Shows a test toast and checks that it does not steal focus |

## How it works

`WM_DEVICECHANGE` is only used as a hint. The truth comes from diffing snapshots of the present device nodes (CfgMgr32), so removals still know the device name and composite devices never cause duplicate toasts. New devices are announced once their driver stack has settled, so the COM port / drive is known. Everything runs on one idle UI thread; there is no polling.

Settings live in `HKCU\Software\UsbAnnouncer`.

## License

[Unlicense](LICENSE) (public domain).
