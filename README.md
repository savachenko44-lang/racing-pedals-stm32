# Racing Pedals v1.0

DIY sim-racing pedals built around an **STM32F103C8T6** and two **HX711** boards, with a Windows configuration app. Two USB HID axes (X = brake, Y = throttle), adjustable response curves and dead zones, custom curve presets, and live telemetry.

> **TL;DR:** STM32 Blue Pill + 2 × HX711 → USB HID joystick, plus the "Racing Pedals · CARBON" app for calibration and curve tuning.

[Русская версия (Russian)](README.ru.md)

![Racing Pedals configuration app](docs/app-screenshot.png)

## Download

**[PedalsConfig.exe](../../releases/latest/download/PedalsConfig.exe)** — Windows, .NET Framework 4.0, no installer required. All builds are on the [Releases page](../../releases).

You can also build the app from source (`PedalsConfig.cs`, .NET Framework 4.0).

## Features

- **Two independent pedals** — brake and throttle, each with its own calibration and curve.
- **Five curve types**: linear, progressive (x²), regressive (sqrt), S-curve, and a custom 5-point curve. Custom control points are dragged directly on the graph.
- **Custom curve presets** are stored on the PC in `curves.txt`, selectable under each graph and restored automatically at startup. Pressing "Save" with a preset selected silently overwrites it — no naming prompt.
- **Dead zone** 0–30 % per pedal, adjustable by click, drag or mouse wheel.
- **Two scales**: `RAW` (raw sensor signal) and `AXS` (final 0..1023 value), plus a graph with a live indicator dot.
- **Auto-connect** to the pedals by VID/PID — no manual COM-port selection needed.
- **Auto-save**: every `SET` / `SETCUSTOM` command is written to the device flash immediately — a separate "Save" button is unnecessary.
- **Diagnostics**: onboard PC13 LED indicates successful/failed zero calibration, HX711 timeout protection (150 ms), and spike rejection.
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

1. Assemble the circuit above and flash `pedals_stm32f103_hx711.ino` with Arduino IDE (board: **Generic STM32F103C**, variant **STM32F103C8**, USB support: **HID (USBComposite)**).
2. Connect the pedals over USB — `PedalsConfig.exe` discovers them automatically.
3. Pedal at rest → **"Ноль" (Zero)**. Pedal fully pressed → **"Максимум" (Max)**.
4. Pick a curve, set the dead zone, and optionally draw and save your own preset.

**Note:** the zero point is re-calibrated on every power-up (median of 32 samples). If fewer than 8 valid samples are available, the stored flash value is used. All other settings are written to flash as soon as they change.

## Firmware

Source: `pedals_stm32f103_hx711.ino`. USB CDC commands: `PING`, `GET`, `SET`, `SAVE`, `CAL0`, `CALMAX`, `SETCUSTOM`, `STREAM`, `FORMAT`, `RESET`, `LOAD`. Configuration is stored in the last flash pages (EEPROM emulation).

Non-blocking HX711 reads with timeout, median of three samples, adaptive filtering, spike rejection (`|raw| >= 8000000`) and stale-data detection (150 ms).

## Configuration app

`PedalsConfig.cs` — C# source (.NET Framework 4.0, no external libraries); `PedalsConfig.exe` — prebuilt binary; `PedalsConfig.ico` — application icon (also embedded into the exe). A desktop shortcut is optional.

Command-line helpers: `pedals_cmd.py`, `pedals_diag.py`, `hid_stream.py`, `pedals_config.py`. **Close `PedalsConfig.exe` before running them** — it holds the COM port open.

## Files

| File | Purpose |
|---|---|
| `pedals_stm32f103_hx711.ino` | STM32 firmware |
| `PedalsConfig.cs` | configuration app source (.NET Framework 4.0) |
| `PedalsConfig.ico` | application icon |
| `curves.txt` | custom curve presets (created by the app, not committed) |
| `docs/wiring-en.png` | wiring diagram (English) |
| `docs/wiring.png` | wiring diagram (Russian) |
| `docs/app-screenshot.png` | application screenshot |
| `*.py`, `run.bat` | diagnostic utilities and quick launch |

Version 1.0 is the stable baseline of both the firmware and the configuration app.
