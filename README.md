# Racing Pedals

**DIY sim-racing pedals.** Two load-cell pedals (brake and throttle) on an STM32 controller, connected to your PC over USB as a standard game controller — with a Windows app to calibrate them and tune exactly how each pedal responds.

**English** | [Русский](README.ru.md)

![Racing Pedals app](docs/screenshots/v2.0.0/pedalsconfig-main.png)

## ⬇ Download

**[→ Releases · latest](https://github.com/savachenko44-lang/racing-pedals-stm32/releases/latest)**

| Archive | What for |
|---|---|
| `RacingPedals-2.0.0-windows.zip` | The app — start here |
| `RacingPedals-firmware-2.0.0.zip` | Controller firmware (with the safety check before flashing) |
| `RacingPedals-Diagnostics-1.0.0.zip` | Diagnostics tool for measuring your pedals |

Unpack anywhere and run `PedalsConfig.exe` — portable, no installation (needs [.NET Framework 4.x](https://dotnet.microsoft.com/download/dotnet-framework), preinstalled on most Windows PCs). The executables are unsigned, so Windows may show a SmartScreen prompt; every archive contains `SHA256SUMS.txt` to verify your download.

> **Updating from 1.x?** Firmware and app 2.0.0 are incompatible with firmware and app 1.x in both directions, and old settings are not transferred. After updating, just calibrate both pedals again — the app walks you through it. [Details](docs/UPDATE_AND_FLASH_2.0.en.md)

## Key features

- 🎛 **Pedals exactly how you like them** — ready-made response curves per pedal (sprint, trail braking, smooth throttle…) plus your own custom nine-point curve.
- 🚦 **16-bit USB HID** at 100 Hz for smooth braking and throttle control.
- ⚖ **Load-cell pedals** — both pedals measure applied force, not just position.
- 🧭 **Simple setup** — connect, calibrate zero and maximum with on-screen prompts, drive.
- 📊 **Separate Diagnostics app** — live graphs, session recordings and measurement exercises when you want to check smoothness or noise.

## What you need

- STM32F103C8T6 (Blue Pill) board
- 2 × HX711 Mini modules
- Brake load cell (author's build: CZL-601, 100 kg) and throttle load cell (author's build: YZC-133, 20 kg)
- USB cable and a pedal mechanism (pedals, bearings, mounts)

![Wiring diagram](docs/wiring-en.svg)

Connect each load cell to its HX711 module (terminals **E+, E−, A+, A−** — check your sensor's datasheet; wire colors differ between sensors).

> **⚠ Before you wire it up:** the author's build powers the HX711 modules from **5 V**, which sets their digital output level. Check that your module and the STM32 pins tolerate this (use a level shifter if in doubt) — 5 V is not universal for every HX711 clone, and the 3.3 V clock signal is formally below the HX711 minimum at 5 V supply. It works in the author's build, but verify your parts; also never drive the pedal inputs while the STM32 is unpowered.

## Getting started

1. Wire it up (diagram above) and flash the firmware — the update guide includes a safety check that runs before anything is written: [Update and flash guide](docs/UPDATE_AND_FLASH_2.0.en.md)
2. Plug in USB with both pedals released, launch the app, and calibrate: **Zero**, then **Max** (start Max with the pedal released, then press–hold–release as prompted), for each pedal.
3. Pick a curve, set the dead zone — done. [Configuring your pedals](docs/CONFIGURING_2.0.en.md) has the full walkthrough with screenshots, including presets and your own curves. (Tip: the first point of your custom curve is the output at rest — it applies even with the pedal released.)

## Diagnostics

![Diagnostics](docs/screenshots/v2.0.0/diagnostics-main.png)

A separate little tool for people who like to measure: live graphs of both pedals, recording a session and playing it back, and guided exercises like "hold a steady 65% throttle". It never changes your controller settings. [Using Diagnostics](docs/DIAGNOSTICS_2.0.en.md)

## Documentation

- [Update, first launch and rollback](docs/UPDATE_AND_FLASH_2.0.en.md)
- [Configuring your pedals](docs/CONFIGURING_2.0.en.md)
- [Using Diagnostics](docs/DIAGNOSTICS_2.0.en.md)
- [Building from source](docs/BUILDING_2.0.en.md)
- [Release notes 2.0.0](docs/RELEASE_NOTES_2.0.0.en.md) · [Known issues](docs/KNOWN_ISSUES_2.0.0.en.md) · [Changelog](CHANGELOG.md)

## Licence

MIT — see [LICENSE](LICENSE).

---
*Developed by Sava*
