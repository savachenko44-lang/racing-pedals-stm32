# Racing Pedals 1.2.5

Configuration app for STM32F103 + dual-HX711 sim-racing pedals. Firmware and the USB CDC protocol remain at **1.1** and are unchanged in this release.

![Racing Pedals 1.2.5 main window](https://raw.githubusercontent.com/savachenko44-lang/racing-pedals-stm32/main/docs/screenshots/v1.2.5/main.png)

## Compatibility

- App **1.2.5 requires firmware 1.1** (`DATA ver=1.1`, nine USER points).
- If the controller already runs firmware 1.1, only `PedalsConfig.exe` needs to be replaced.
- **Firmware 1.0 is not supported.** The app detects the old `GET` reply, disables writes and asks for a firmware update. There is no automatic upgrade and **no import of old five-point curves**: back up your calibration before moving from 1.0 and follow the update guide.
- Since 1.2.1 brake and throttle presets are stored in separate files; the old shared `curves-v2.txt` is not imported. Active curves, calibration and dead zones on the controller are preserved.

## What is new in 1.2.5

- Fixed the out-of-buffer repaint path for changing AXIS percentages on both pedals: no intermediate native text/background draw before the buffered paint.
- An unchanged displayed percentage no longer triggers a repaint; changing one pedal does not repaint the other pedal's readout.
- Font, size, colour, position, AXIS rounding and the 16 ms telemetry interval are unchanged.

## From 1.1.1 to 1.2.5

- **1.2.0.** A completely new graphite Windows UI: symmetric brake/throttle panels, a large AXIS percentage, a separate grey RAW scale, COM state and the actual firmware version. Five curve-type tiles show real curve shapes; plots gained percentage axes, nine editable USER points and a live marker. COM selection and full-reset confirmation moved into modal Settings; an About dialog was added. `RESET` and `FORMAT` wording was clarified, and the icon was embedded in the EXE in seven sizes. Calibration, `Y[0]` behaviour, auto-connect, flash format and preset locations were preserved.
- **1.2.1.** Fixed rounded button corners. Dragging a point now repaints only its own pedal card; unchanged controller replies no longer redraw the plots. Brake and throttle presets were split into `curves-brake.txt` and `curves-throttle.txt`; the old shared file is not imported. Service `OK` replies and the separate response line under the header were removed. Firmware and protocol stayed at 1.1.
- **1.2.2.** Removed the mass enable/disable churn of both pedals' controls during writes and reads. Repeated input is blocked at handler level; all 11 configuration fields are preserved.
- **1.2.3.** Refreshed the main window, Settings and About: darker background, glowing accent bars, gradient buttons, calibration icons, crosshair and speedometer markers. Both cards and both plots now update independently. Presets and COM use branded combo boxes; overwriting a preset needs confirmation. Connection status was aligned, a confirmed-session indicator added, and clipped headings fixed.
- **1.2.4.** Main red accent changed to `#FF0000`; plots blend smoothly from the side-bar glow into the card background. Preset create/delete, `RESET`/`FORMAT` and notifications use one branded dialog style; Cancel is the default for deletion and Escape works.
- **1.2.5.** See above: buffered AXIS percentage repaint with no intermediate native draw.

Firmware, protocol, write timings and telemetry rate remain at 1.1 throughout 1.2.x. Full history: [CHANGELOG.md](https://github.com/savachenko44-lang/racing-pedals-stm32/blob/main/CHANGELOG.md).

## Release assets

| Asset | Contents | SHA-256 |
|---|---|---|
| `RacingPedals-1.2.5-windows.zip` | `PedalsConfig.exe`, `run.bat`, README (EN/RU), CHANGELOG, 1.2.5 test report, SHA256SUMS | `A7492379B4966FCDE6B119BA14F9A2A721B51816E261E86F6AFDB87A13342D79` |
| `RacingPedals-firmware-1.1.zip` | Verified firmware BIN, Arduino sketch sources, flashing guide, SHA256SUMS | `D2D1F3FF3AEBEEB9DBABB37E94601CAC73645E9C23D528EE2D43A43B870575AD` |

The firmware BIN inside the archive has SHA-256 `fd7d2b42d28b7c0fe54f1b6335fc6d6238a46ff72e48388b88d125e6dfbcef34`, the same as the firmware asset in release `v1.1.1`. ELF and MAP files are intentionally not included in the archive.

## Installation

1. To update the app only, extract `RacingPedals-1.2.5-windows.zip` anywhere and run `PedalsConfig.exe` or `run.bat`. No installer is needed; Windows with .NET Framework 4.0 is required.
2. If the controller still runs firmware 1.0, flash firmware from `RacingPedals-firmware-1.1.zip` first, then install the app. Do **not** run a full chip erase when upgrading from 1.0 — it destroys stored calibration. See `UPDATE_AND_TEST_1.1.ru.md` inside the firmware archive for details.
3. Flash over ST-Link/SWD (`SWDIO = PA13`, `SWCLK = PA14`), load address `0x08000000`; BIN size is 32,180 bytes.

## Verification

- The full WinForms test suite passed, including 20 simulated reconnect cycles; repaint scope and both AXIS indicators were checked separately.
- Six read-only telemetry sessions were run against firmware 1.1; all 11 `GET` fields matched before and after. No real settings writes, calibration, `RESET` or `FORMAT` were performed.
- Launching the app from the extracted ZIP in a directory containing a space was verified.
- Still manual: physical USB replug, simulator run, and Windows DPI changes.

Report: [TEST_REPORT_1.2.5.md](https://github.com/savachenko44-lang/racing-pedals-stm32/blob/main/docs/TEST_REPORT_1.2.5.md).
