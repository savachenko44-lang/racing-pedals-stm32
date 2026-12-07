# Racing Pedals 2.0.0 — Known Issues

[Русская версия](KNOWN_ISSUES_2.0.0.ru.md)

This document lists known defects that are **present** in the Firmware
2.0.0 / Racing Pedals 2.0.0 / Diagnostics 1.0.0 release and deferred to
future versions. None of the defects below is fixed in this release.

## Diagnostics 1.0.0

### Recording may start from a stale snapshot after a broken GET

If, after a GET error, a delayed UI update applies an earlier valid
configuration snapshot, the record button may become available even
though that snapshot was already revoked by the error. No new valid
DATA arrived after the error. This happens only with a rare event
ordering (a delayed UI update). Firmware and Racing Pedals are not
affected by it.

**Workaround:** after any connection/GET error, do not start recording
until the app has received a new valid DATA (reconnect if needed) and
shows the current configuration. Do not rely on the record button being
available immediately after an error.

### Lost auto-retry on a manual port change (A→B)

If the first Open on a manually selected new COM port fails
temporarily, the scheduled auto-retry for the new port may not be
armed. Recordings are not mixed or damaged.

**Workaround:** press reconnect manually.

### Pause/resume replays part of an inter-frame gap

When playing back a CSV, pause/resume may re-wait part of an
inter-frame interval that has already elapsed. The recordings
themselves, their timestamps, and playback without pause are
unaffected.

**Workaround:** expect frame display around pause/resume to be later
than real time; do not use pause for timing-critical checks.

## Racing Pedals 2.0.0

### A preset whose name starts with `# axmax=` cannot be re-read

If, in UserCurve, you save a preset with a name starting with `# axmax=`
(for example `# axmax=wet`), the app writes a file it later cannot read
back: that pedal's preset list becomes empty and new saves are rejected
until the offending file is renamed or deleted. Controller settings and
other presets are not damaged.

**Workaround:** do not start preset names with `# axmax=`. If such a
file already exists, rename or delete it manually in the presets folder.

### Preset conflict while disconnected in a modal dialog

If the preset file changes on disk while you save a selection, a
conflict dialog opens; if the controller connection is lost while that
dialog is open, closing it may throw an exception and require an app
restart. The conflict file is not overwritten, and HID/Flash are not
damaged.

**Workaround:** restart the app, reconnect, and repeat the selection.

### A plain ERR on GET may leave the session in Ready

On a plain `ERR` in reply to an ordinary (unaddressed) GET, the app may
temporarily allow editing before a full resync and then disconnect on
the old timeout.

**Workaround:** after a response error, reconnect and wait for a full
data read before changing settings.

## Known limitations (not release defects)

- **No migration of old settings.** The 1.x pair and the 2.0.0 pair are
  incompatible in both directions; after flashing 2.0.0, calibrate ZERO
  and MAX for both pedals again. Old presets are not imported.
- The executables are unsigned — verify the SHA-256 of the exact files you use.
- SCK is 3.3 V with the HX711 powered at 5 V: formally below
  `VIH_min = 0.7·DVDD = 3.5 V` (no level shifter installed); FT inputs
  are not safe with the STM32 unpowered.
- Diagnostics 1.0.0 has no built-in filter comparison: the firmware
  filter remains Median3 with no additional smoothing.
- Real 125/150% DPI, multi-monitor and Snap for the main window were
  not separately checked. Pedals were checked in a short Le Mans
  Ultimate session; long racing sessions were not tested separately.
