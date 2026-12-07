# Configuring your pedals — Racing Pedals 2.0.0

[Русская версия](CONFIGURING_2.0.ru.md)

This guide covers first-launch calibration and day-to-day setup in Racing Pedals 2.0.0. For installing and flashing firmware first: [Update and flash guide](UPDATE_AND_FLASH_2.0.en.md).

> After flashing firmware 2.0.0, settings from previous versions are **not** migrated. Calibrate ZERO and MAX for both pedals from scratch.

## 1. First connection

1. Connect the controller over USB with **both pedals fully released**. Do not touch the pedals while the controller collects its start auto-zero.
2. Start `PedalsConfig.exe`. It finds the controller itself and checks the protocol version (`proto=2.0.0`). The status line shows the connection, firmware and app versions.
3. Until MAX is saved for a pedal, that pedal shows the yellow **“Configure MAX”** status — the axis still works meanwhile.

## 2. Calibration: Zero, then Max

For each pedal, in this order:

![Zero calibration dialog](screenshots/v2.0.0/pedalsconfig-calibration-zero-brake.png)

**Zero** — with the pedal fully released and still, click **Zero** and keep the pedal released until the dialog completes.

**Max** — click **Max** with the pedal **released**. The dialog first measures the idle position: do not press anything during that window. Then follow the prompts: press fully, hold, and release.

![Max calibration dialog](screenshots/v2.0.0/pedalsconfig-calibration-max-brake.png)

- Brake: one sustained full press.
- Throttle: five full presses (five stages in the dialog).

Confirm **Save** in the dialog. A calibration is real only after the read-back-confirmed Save — the yellow status clears only then. **Retry** discards the candidate and restarts the measurement; **Cancel** aborts with no changes to saved settings.

## 3. Curves, dead zone and presets

Each pedal has five curve modes:

- **Linear** — straight response.
- Three built-in nine-point presets per pedal — brake: *Trail Braking*, *Progressive*, *Threshold*; throttle: *Smooth Throttle*, *Partial Throttle*, *Progressive Gas*.
- **UserCurve** — a custom nine-point curve (0–65535). Drag points on the graph (changes apply when you release the point), or select a point and use the arrow keys (PageUp/PageDown for larger steps, Home/End for extremes).

The **dead zone** (0–30 %) is set per pedal by its slider; within it, the output stays at the curve's first point. That first point (Y0) is the output at rest: it applies even with the pedal fully released, so a non-zero Y0 shows as a non-zero idle percentage in the app.

**Presets** (your own nine-point curves stored on the PC, separately per pedal) are managed **only in UserCurve mode**: apply, save and delete controls enable only there. “Reset curve” under a graph restores the nine UserCurve points of that pedal to linear and keeps the mode and calibration.

## 4. Settings and About

![Settings dialog](screenshots/v2.0.0/pedalsconfig-settings.png)

The **Settings** dialog shows the COM port, allows refreshing and disconnecting, and contains **Full reset**, which erases the pedal calibration in the controller to factory defaults (after confirmation; presets on the PC are kept, recalibration is required afterwards).

![About dialog](screenshots/v2.0.0/pedalsconfig-about.png)

**About** shows the controller, firmware, protocol and app versions.

## 5. Ranges the firmware enforces

Span (pedal travel in ADC counts) 1000…10 000 000; zero and `zero+span` strictly inside (−8 000 000, 8 000 000); dead zone 0–30 %; nine USER points 0–65535; HID axes 0–65535.

## 6. If something looks wrong

- “No signal” status: the sensor channel has no fresh valid samples for over a second — check HX711 wiring and power.
- Yellow “Configure MAX”: MAX has not been saved yet — repeat the Max calibration above.
- After a response error, reconnect and wait for a full data read before changing settings.

Deferred defects with workarounds: [Known issues](KNOWN_ISSUES_2.0.0.en.md).
