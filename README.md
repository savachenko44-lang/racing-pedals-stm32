# Racing Pedals v1.1

DIY sim-racing pedals built around an **STM32F103C8T6** and two **HX711** boards, with a Windows configuration app. Two USB HID axes (X = brake, Y = throttle), adjustable response curves and dead zones, custom curve presets, and live telemetry.

> **TL;DR:** STM32 Blue Pill + 2 × HX711 → USB HID joystick, plus the "Racing Pedals · CARBON" app for calibration and curve tuning.

[Русская версия (Russian)](README.ru.md)

![Racing Pedals configuration app v1.1.1](docs/app-screenshot.png)

## Download

**[PedalsConfig.exe](../../releases/latest/download/PedalsConfig.exe)** — Windows, .NET Framework 4.0, no installer required. All builds are on the [Releases page](../../releases).

Run `build.bat` to build the app from source (.NET Framework 4.0 compiler). Use matching 1.1 versions of the firmware and app.

> **Compatibility:** firmware 1.1 and app 1.1.x must be used together. App 1.1.1 rejects firmware 1.0: it detects the old `GET` response, blocks all writes and asks you to update. Firmware 1.1 rejects the five-value `SETCUSTOM` sent by app 1.0 and returns 9 values in `GET`, which the old app cannot display correctly. Update the firmware and the app as a pair.

## Features

- **Two independent pedals** — brake and throttle, each with its own calibration and curve.
- **Five curve types**: linear, progressive (x²), regressive (sqrt), S-curve, and a custom nine-point curve. Drag every point vertically, including both endpoints. The points are evenly spaced over the travel after the dead zone.
- **Custom curve presets** are stored in `curves-v2.txt` next to the app or under `%APPDATA%\RacingPedals`. Pressing "Save" with a preset selected overwrites it. The 1.0 preset file is left untouched.
- **Dead zone** 0–30 % per pedal, adjustable by click, drag or mouse wheel.
- **Two scales**: `RAW` (raw sensor signal) and `AXS` (final 0..1023 value), plus a graph with a live indicator dot.
- **Auto-connect** to the pedals by VID/PID — no manual COM-port selection needed.
- **Auto-save**: dragging a curve point only updates the preview. Releasing a changed point sends one `SETCUSTOM`; unchanged settings do not write to flash. The "Save" button below the graph saves a PC preset.
- **Diagnostics**: PC13 indicates signal loss, rejected samples, and normal operation.
- Dark "carbon" UI with a high-contrast fallback and visible keyboard focus.

## Hardware and wiring

![Wiring diagram](docs/wiring-en.png)

### [Схема подключения (Russian diagram)](docs/wiring.png)

| Pedal | DT | SCK |
|---|---|---|
| Brake | `PA0` | `PA1` |
| Throttle | `PA2` | `PA3` |

Both HX711 modules are powered from **3.3 V**, share a common ground, and use the **RATE = 80 Hz** jumper. Load cells connect to `E+ / E− / S− / S+` (wire colors vary between sensors — check your datasheet).

- **USB**: HID joystick (X = brake, Y = throttle) + virtual COM port for configuration.
- **Flashing**: ST-Link, `SWDIO = PA13`, `SWCLK = PA14`. Do not disable the SWD interface in firmware.
- VID `0x1EAF`, PID `0x5710`, product string `Racing Pedals`; configuration COM port is interface `MI_01`.

## Quick start

1. Assemble the circuit above and flash `pedals_stm32f103_hx711.ino` with Arduino IDE using **Generic STM32F103C series**, **STM32F103C8**, and upload method **STLink**. See the [Arduino IDE settings, hardware checklist, and rollback guide (Russian)](docs/UPDATE_AND_TEST_1.1.ru.md).
2. Connect the pedals over USB — `PedalsConfig.exe` discovers them automatically.
3. Pedal at rest → **"Ноль" (Zero)**. Pedal fully pressed → **"Максимум" (Max)**.
4. Pick a curve, set the dead zone, and optionally draw and save your own preset.

The saved zero is used at startup. For a channel without a saved zero, leave the pedal released while it collects 32 valid samples; the other channel and USB continue to work.

**Updating from 1.0:** back up calibration before flashing. Update the firmware first without erasing the last two flash pages, then update the app. Valid stored zero and span are retained; dead zones above 30% are capped at 30%. Both modes start at LIN and the USER points are reset. Old curves and PC presets are not imported. The legacy flash data can be overwritten by subsequent 1.1 saves; rolling back needs the backup or recalibration.

## Firmware

Source: `pedals_stm32f103_hx711.ino`. Build for **STM32F103C8 (64 KiB)** with STM32F1 core `2022.9.26`; the `.bin` loaded at `0x08000000` must not extend past `0x0800F800`.

HX711 is polled continuously (80 Hz sensor setting), with median-of-three and adaptive filtering. The signal is lost **150 ms after the last accepted reading**; samples with `|raw| >= 8000000` do not restart the timer. The affected HID axis and reported axis value go to zero until readings recover. With valid readings, USER outputs `Y[0]` at rest and throughout the dead zone, even when nonzero. Maximum travel outputs `Y[8]`. The plot shows the dead-zone plateau and the app displays the configured nonzero idle percentage.

The configuration journal alternates between physical 1 KiB pages at `0x0800F800` and `0x0800FC00`. Each holds up to 14 records. A new record is verified and committed with its final halfword; boot selects the latest valid generation with a matching CRC. When the target page fills, only that page is erased; the previous commit is on the other page. A page erase can briefly stall this single-bank MCU.

### USB CDC 1.1

- `PING` returns `PONG`. `GET` returns `DATA ver=1.1` with calibration, `validB`/`validT`, `axB`/`axT` and nine values each in `customB` and `customT`.
- `SETCUSTOM B 0,128,256,384,512,639,767,895,1023` (or `T`) accepts exactly nine integers in `0…1023`. `SET` accepts `dzB`/`dzT`, `curveB`/`curveT` and `spanB`/`spanT`. `CAL0 B|T` and `CALMAX B|T` require fresh readings.
- `STREAM ON` enables `STREAM rawB=… axB=… rawT=… axT=… validB=… validT=… zB=… zT=…` at about 10 Hz; `STREAM OFF` stops it.
- `SAVE` persists the configuration and `LOAD` reloads it. `RESET` restores span, dead zone and mode defaults but keeps zero and USER points. `FORMAT` resets all settings and starts auto-zero; it is a factory reset, not a physical wipe. Commands report `OK` or `ERR …`.

## Configuration app

`PedalsConfig.cs` — C# source (.NET Framework 4.0, no external libraries); `PedalsConfig.exe` — prebuilt binary; `PedalsConfig.ico` — application icon (also embedded into the exe). A desktop shortcut is optional.

Diagnostics: `python pedals_cmd.py COM3 "PING" "GET"`, `pedals_diag.py`, and `python hid_stream.py 3` (three seconds). `pedals_config.py` is a legacy Tkinter app without USER editing. Close `PedalsConfig.exe` before using another COM client.

## Files

| File | Purpose |
|---|---|
| `pedals_stm32f103_hx711.ino` | STM32 firmware |
| `PedalsConfig.cs` | configuration app source (.NET Framework 4.0) |
| `PedalsConfig.ico` | application icon |
| `curves-v2.txt` | nine-point presets (created by the app, not committed) |
| `docs/wiring-en.png` | wiring diagram (English) |
| `docs/wiring.png` | wiring diagram (Russian) |
| `docs/app-screenshot.png` | application screenshot |
| `*.py`, `run.bat` | diagnostic utilities and quick launch |

Firmware curve and flash fault-injection tests: `c++ -std=c++11 tests/pedal_firmware_tests.cpp -o pedal_firmware_tests` and run the resulting executable.
