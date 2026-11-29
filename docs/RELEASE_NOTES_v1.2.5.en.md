# Racing Pedals 1.2.5

![Racing Pedals 1.2.5 main window](https://raw.githubusercontent.com/savachenko44-lang/racing-pedals-stm32/v1.2.5/docs/screenshots/v1.2.5/main.png)

## Highlights

- Completely redesigned dark interface.
- Improved 9-point curve editor.
- Independent brake and throttle presets.
- Real-time readings visualization.
- Updated Settings and About windows.
- New application icon.
- Fixed UI and numeric indicator flicker.
- Improved application responsiveness.

## Compatibility

- Compatible with firmware 1.1. If firmware 1.1 is already installed, no reflashing is required — only replace `PedalsConfig.exe`.
- **Firmware 1.0 is not supported.** There is no automatic upgrade and no import of old shared presets. Back up your calibration before upgrading and follow the firmware update guide.
- When updating the app only, calibration, active curves and dead zones on the controller are preserved.

## Installation and update

1. Extract `RacingPedals-1.2.5-windows.zip` and run `PedalsConfig.exe` (or `run.bat`). No installer required; Windows with .NET Framework 4.0.
2. If the controller still runs firmware 1.0, flash firmware from `RacingPedals-firmware-1.1.zip` first, then install the app. Do not perform a full chip erase when upgrading from 1.0 — it destroys stored calibration. See `UPDATE_AND_TEST_1.1` inside the firmware archive for details.

Full change history: [CHANGELOG.md](https://github.com/savachenko44-lang/racing-pedals-stm32/blob/v1.2.5/CHANGELOG.md).

Created by a sim racer, for sim racers.

**Developed by Sava**
