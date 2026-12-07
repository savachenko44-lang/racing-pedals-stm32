# Racing Pedals 2.0.0 — update, first launch, rollback

English | [Русская версия](UPDATE_AND_FLASH_2.0.ru.md)

This guide is the 2.0.0 update/rollback instruction. The historical
1.1 guide (`UPDATE_AND_TEST_1.1.ru.md`) describes the old pair and
must not be used for 2.0.0.

## 1. What you are updating to — and what breaks

| Component | Version |
|---|---|
| Firmware (STM32F103C8) | **2.0.0** |
| Racing Pedals app (`PedalsConfig.exe`) | **2.0.0** |
| USB CDC protocol (`proto`) | **2.0.0** |
| Diagnostics (`Diagnostics.exe`) | **1.0.0** (separate download) |
| HID axes | X = brake, Y = throttle, **0–65535** |

> **No backward compatibility. No transfer of old settings.**
> Firmware 1.x / app 1.2.5 and the 2.0.0 pair are incompatible in
> both directions. Nothing — calibration, curves, dead zones, PC
> presets from old files — is migrated. After flashing 2.0.0 you
> must calibrate ZERO and MAX for **both** pedals again. Settings
> written by 2.0.0 firmware are likewise not understood by the old
> firmware; do not expect them to survive a rollback.

Prerequisites: Windows with .NET Framework 4.0 (the EXEs need no
installer; they are **unsigned**, so Windows may show a SmartScreen
prompt — verify SHA-256 first, step 2). For building from source you
additionally need arduino-cli 1.6.0, STM32F1 core 2022.9.26
(USBComposite 0.99 **from the core**, not a user library) and the
.NET Framework C# compiler; the firmware FQBN is
`stm32duino:STM32F1:genericSTM32F103C:device_variant=STM32F103C8,upload_method=STLinkMethod,cpu_speed=speed_72mhz,opt=osstd`.

> **Flashing a real controller is a separate, explicitly permitted
> step.** Section 3 verifies everything without touching hardware.
> Do not run the `-DoFlash` path — or any other programmer — until
> the flashing itself has been separately approved for your board.

## 2. Verify the package before anything else

1. Unpack the archive(s) to a clean folder (any path, spaces are OK).
2. Compare SHA-256: the kit-level `SHA256SUMS.txt` lists the three
   archives; each archive contains its own `SHA256SUMS.txt` for its
   files. In PowerShell:
   `Get-FileHash RacingPedals-firmware-2.0.0.zip -Algorithm SHA256`
   must match the published value. A mismatch means the copy is
   incomplete or altered — stop and re-download/re-copy.
3. Inside the firmware archive, `firmware_build_manifest.json` records
   the original release build (BIN/MAP/ELF sizes and SHA-256) and the
   archive's own `SHA256SUMS.txt` lists the shipped BIN. The trusted
   BIN SHA-256 for the gate below is the `bin_sha256` in that manifest,
   cross-checked against `SHA256SUMS.txt` (and ultimately against the
   published kit-level `SHA256SUMS.txt` for the archive itself).

## 3. Preflight gate (dry-run, no hardware access)

This procedure works from a clean unpack of the firmware archive only —
no internal project artifacts are needed. The shipped manifest binds
the *original* build's MAP/ELF; a local rebuild may produce a BIN
matching the published SHA-256 while its MAP/ELF differ (build paths
and other non-code inputs), so the manifest is **not** passed to the gate for a
local rebuild. Instead, BIN identity is established by the trusted
SHA-256, and addresses/bounds are checked by the gate against your
rebuild's own MAP/ELF — nothing is weakened: `-RequireExpectedSha`
stays mandatory and the wrapper still re-verifies the staging SHA.

1. Rebuild the firmware from the unpacked `sketch/` sources into a
   fresh build folder (`--build-path`, not `--output-dir` — the gate
   needs `build.options.json` and `compile_commands.json`):

   ```powershell
   arduino-cli compile `
     --fqbn stm32duino:STM32F1:genericSTM32F103C:device_variant=STM32F103C8,upload_method=STLinkMethod,cpu_speed=speed_72mhz,opt=osstd `
     --build-path <local-build-folder> sketch\pedals_stm32f103_hx711
   ```

2. Verify your rebuilt BIN against the trusted SHA-256 (from section 2, item 3):

   ```powershell
   Get-FileHash <local-build-folder>\pedals_stm32f103_hx711.ino.bin -Algorithm SHA256
   ```

   It must match the shipped BIN's SHA-256 exactly. If it does not,
   stop — your toolchain differs; do not use a non-matching rebuild.

3. Release gate on your rebuild (trusted SHA, no `-Manifest`):

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\preflash_check.ps1 `
     -BuildDir <local-build-folder> -ExpectedSha <trusted-BIN-SHA256> `
     -RequireExpectedSha
   ```

4. Same checks via the flashing wrapper, dry-run (no `-DoFlash`):

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\flash_with_check.ps1 `
     -BuildDir <local-build-folder> -ExpectedSha <trusted-BIN-SHA256>
   ```

The check succeeds only if all of these hold: exact release FQBN, vector at `0x08000000`, SP/Reset
valid, `BIN.Length ≤ 63488`, image end `0x08000000+BIN.Length` not
overlapping the settings journal at `0x0800F800`, MAP end == BIN end
(against your rebuild's MAP), and the BIN SHA matching the trusted
value. The wrapper checks an isolated staging copy and re-verifies the
SHA before any use; arbitrary write addresses are refused, and its
erase (when flashing is approved) covers pages 0–61 only — never the
journal pages 62–63.

> Do **not** add `-Manifest firmware_build_manifest.json` to steps 3–4
> for a local rebuild: that manifest describes the original internal
> build's MAP/ELF, which a rebuild does not reproduce byte-for-byte, so
> the gate would (correctly) reject the mismatched set. The manifest's
> role for you is only as the source of the trusted BIN SHA/size in
> section 2, item 3. (The packager itself uses the full manifest mode internally,
> on the original linked build set, before publishing anything.)

## 4. Update procedure (flashing step needs separate permission)

1. Close Racing Pedals and Diagnostics. Back up anything you may
   legitimately need later in a form the old pair can use (old
   release files). Do **not** expect settings to transfer.
2. Flash `pedals_stm32f103_hx711.ino.bin` at `0x08000000` with the
   approved tool/procedure for your board — only after preflight has
   succeeded for that exact BIN (SHA-256).
   Mass erase is not part of this procedure.
3. Replace `PedalsConfig.exe` with 2.0.0 (delete or keep separate
   the old copy; do not mix old presets folders expecting import).
4. Diagnostics 1.0.0 is independent: unpack and run it separately
   when needed.

## 5. First launch — pedals released, then calibrate

1. Connect the controller over USB with **both pedals fully
   released**. Keep hands off the pedals: at boot the firmware
   collects its start auto-zero from released pedals and continues
   working on the factory effective span meanwhile.
2. Start Racing Pedals 2.0.0. It finds the controller itself
   (checks `proto=2.0.0`). Both pedals show the yellow
   “Configure MAX” status until their MAX is saved.
3. Each pedal, in turn, in this order — **Zero first, then Max**:
   - **Zero:** with the pedal fully released and still, press **Zero**
     and follow the dialog (keep the pedal released until it completes).
   - **Max:** start the **Max** calibration with the pedal **released**
     — do not hold it pressed when you start. First wait for the idle
     window to complete with the pedal released; only then, following
     the dialog prompts, press fully, hold, and release (brake: one
     sustained press; throttle: the presses the dialog asks for —
     five stages). Then confirm Save in the dialog.
   A calibration is real only after the read-back-confirmed Save.
4. Repeat for the second pedal. The yellow status clears per pedal
   only after its MAX Save is confirmed. Preset controls (apply/save/
   delete) are available only in the **UserCurve** curve mode, per
   pedal.
5. Sanity check: move each pedal — AXIS follows 0→full travel,
   at rest it returns to the configured idle value; restart the
   app (and, if you can, power-cycle USB) and confirm the saved
   zero/span are retained and the yellow status stays cleared.

For curve choices, presets and day-to-day setup see the [Configuring guide](CONFIGURING_2.0.en.md).

Ranges the firmware enforces: span `1000…10_000_000`; zero and
`zero+span` strictly inside `(-8_000_000, 8_000_000)`; dead zone
0–30 %; nine USER points 0–65535. `FORMAT` is a factory reset
through the journal (not a physical wipe) and starts auto-zero
again — release the pedals for it.

## 6. Diagnostics 1.0.0

Separate `RacingPedals-Diagnostics-1.0.0.zip`. It provides Live
telemetry, CSV recording and playback, measurement exercises, and
separate Windows HID readings. It records `session_source`,
`session_generation` and `config_rev`, so recordings from different
sessions are never silently mixed. Built-in filter comparison is
**not** included in Diagnostics 1.0.0: offline filter experiments were
engineering studies; the firmware filter remains Median3. Note the measurement points differ:
`STREAM raw…` is processed in ADC coordinates, `DIAG raw` is the
unfiltered HX711 code, firmware `hid` is calculated, and Windows
HID is what the host actually reads (see
`docs/DIAG_PROTOCOL_2.0.md`).

## 7. Rollback to the previous agreed pair

Target: app 1.2.5 + firmware 1.1 from the old release.

1. Flash the old firmware BIN and run the old EXE. **Recalibrate
   ZERO and MAX for both pedals** — 2.0.0 settings do not transfer
   back (the old firmware rejects journal records carrying the new
   MAX-flag bits and falls back accordingly).
2. The only alternative to recalibration is restoring **your own
   compatible dump** (written by the same firmware/schema you are
   returning to). That restore is a separate, explicitly permitted
   operation: it writes only journal pages 62–63
   (`0x0800F800–0x0800FFFF`), never a mass erase, and must be
   verified by read-back. Without that separate permission, roll
   back by recalibration only.
3. A “clean start” (empty journal, `CFG Empty`) likewise means
   erasing **only** pages 62–63 under separate approval — `FORMAT`
   does not empty the journal, it writes factory defaults.

## 8. Known limitations

Deferred defects present in this release (Diagnostics B-01 and
PedalsConfig/Diagnostics N-01…N-05) are **not fixed**; see
`docs/KNOWN_ISSUES_2.0.0.en.md` / `.ru.md` for the list and workarounds.

- The executables are unsigned — always verify the SHA-256 of the
  exact files you use.
- SCK is 3.3 V with HX711 powered at 5 V: formally below
  `VIH_min = 0.7·DVDD = 3.5 V` (no level shifter installed). FT
  inputs are not safe with the STM32 unpowered.
- Flashing a real board, journal backup/restore, and behaviour on
  power loss during a write are separate checks, not covered by the
  dry-run gate in section 3.
