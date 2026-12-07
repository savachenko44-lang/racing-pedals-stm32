# Using Diagnostics — Racing Pedals Diagnostics 1.0.0

[Русская версия](DIAGNOSTICS_2.0.ru.md)

Diagnostics is a separate engineering tool shipped in `RacingPedals-Diagnostics-1.0.0.zip`. It measures the pedals without changing controller settings: close Racing Pedals first if it is connected.

![Diagnostics main window](screenshots/v2.0.0/diagnostics-main.png)

## Connecting and live graphs

1. Select the controller's COM port (auto-detected list; use **Refresh** if needed) and click **Connect**. The status line shows firmware/protocol versions and the current configuration.
2. Live per-sample telemetry streams for both channels. Each graph can show:
   - **RAW** — the raw HX711 code before filtering;
   - **Median** — median-of-three result;
   - **Filtered** — the value actually used by the firmware (in 2.0.0 this equals Median);
   - **HID** — the firmware-calculated axis value (0–65535 scale).
3. The text readouts under each graph show sequence, device time, sample rate, validity, drops and duplicates. **No fresh measurements** means the channel is stale or disconnected.
4. Display mode switches between percent of calibrated travel and raw ADC coordinates; mouse wheel zooms, dragging pans.

Note the measurement points differ: `STREAM raw…` in the main app is processed in ADC coordinates, `DIAG raw` here is the unfiltered HX711 code, firmware `hid` is calculated by the controller, and the separate **Windows HID** tab reads what the host actually receives. See [DIAG protocol 2.0](DIAG_PROTOCOL_2.0.md).

## Recording telemetry to CSV

1. Click **Start recording** and choose the file. Recording starts only from a valid, current configuration snapshot.
2. Move the pedals as needed for your measurement.
3. Click **Stop recording**. The file is published only if the whole recording was written cleanly; partial data is never silently presented as complete.

Each record carries session generation and configuration revision, so recordings are never silently mixed across sessions or settings changes.

## Playback

**Open CSV** loads a Diagnostics recording; **Play/Pause** replays it with the original timing. The status line reports frame counts (frames, valid SAMPLE records, HID values).

![Telemetry playback](screenshots/v2.0.0/diagnostics-playback.png)

## Measurement exercises

The **Exercises** tab runs guided measurements (for example, recording the signal at rest, or holding a target percentage) on a chosen channel with a target value, tolerance and repetitions.

![Exercise in progress](screenshots/v2.0.0/diagnostics-exercise.png)

Press **Start**, follow the on-screen prompts (press / hold / release as instructed), and read the result at the end of each attempt. Exercises only observe the signal — they never write calibration or settings to the controller.

## Limitations

Deferred defects in Diagnostics 1.0.0 (with workarounds) are listed in [Known issues](KNOWN_ISSUES_2.0.0.en.md). There is no built-in filter comparison in Diagnostics 1.0.0: the firmware filter remains Median-of-three with no additional smoothing.
