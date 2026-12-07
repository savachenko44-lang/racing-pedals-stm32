# Racing Pedals 2.0.0 — Release Notes

[Русская версия](RELEASE_NOTES_2.0.0.ru.md)

Release contents:

| Component | Version | File / archive |
|---|---|---|
| STM32F103C8 firmware | **2.0.0** | `RacingPedals-firmware-2.0.0.zip` (BIN 48180 bytes) |
| Racing Pedals app | **2.0.0** | `RacingPedals-2.0.0-windows.zip` (`PedalsConfig.exe`) |
| Diagnostics | **1.0.0** | `RacingPedals-Diagnostics-1.0.0.zip` |
| USB CDC protocol | **2.0.0** (`proto=2.0.0`) | — |

## What's new in 2.0.0

- 16-bit HID axes X (brake) and Y (throttle), 0–65535.
- Built-in nine-point curves per pedal: linear plus three presets per
  channel — Brake: Trail Braking, Progressive, Threshold; Throttle:
  Smooth Throttle, Partial Throttle, Progressive Gas. The user curve is
  a separately editable nine points, 0–65535 (UserCurve).
- Signal filter is Median3 with no additional smoothing; on signal loss
  the HID channel goes to 0 150 ms after the last accepted sample.
- Addressed ZERO/MAX calibration with `q`/`a` correlation; a Save is
  confirmed by an addressed GET read-back. Each pedal's MAX has a stored
  flag (`maxknown`); until a confirmed MAX Save the app shows the yellow
  "Configure MAX" status.
- Custom preset controls are available only in UserCurve mode, separately
  per pedal.
- Diagnostics 1.0.0: Live telemetry, CSV recording/playback, measurement
  exercises and separate Windows HID readings. There is no built-in
  filter comparison; the filter remains Median3.
- The firmware preflight gate is now also mandatory during release
  packaging: the packager rejects a BIN over 63,488 bytes before creating
  any archive or manifest. For the verify-from-a-clean-unpack procedure
  see `docs/UPDATE_AND_FLASH_2.0.en.md`, section 3.

## Breaking changes

> **No backward compatibility and no migration of old settings.**
> Firmware 1.x / app 1.2.5 and the 2.0.0 pair are incompatible in both
> directions. After flashing 2.0.0, calibrate ZERO and then MAX from
> scratch for both pedals (start MAX with the pedal released, then
> press/hold/release following the dialog). Old presets and curves are
> not imported. Outdated 1.2.5 screenshots are not part of the 2.0.0 kit.

## Known issues

Deferred Diagnostics 1.0.0 and Racing Pedals 2.0.0 defects are
**not fixed** in this release; see
`docs/KNOWN_ISSUES_2.0.0.en.md` / `.ru.md` for details and workarounds.

## Integrity verification

- Archive SHA-256 values are in the kit-level `SHA256SUMS.txt`; each
  archive contains its own `SHA256SUMS.txt`.
- Accepted binaries (used without a rebuild): firmware BIN 48180 bytes,
  SHA-256 `34C856061E4E1F3E9A43A5C3BC6509F87168CCE47DBB12E7184955385A53C508`;
  `PedalsConfig.exe` 1960960 bytes, SHA-256
  `C26E42004F855FB0DFA660B2209ECE40892376973BB2FD40B848E858982E21AA`;
  `Diagnostics.exe` 140288 bytes, SHA-256
  `3963B143A24130D7FE32F459E5A4CB757AC48C8AD85C909E27A5E2EF72F92FF1`.
- The executables are unsigned — always verify the SHA-256 of the exact
  files you use.
