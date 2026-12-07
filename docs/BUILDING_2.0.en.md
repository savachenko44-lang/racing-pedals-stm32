# Building from source

[Русская версия](BUILDING_2.0.ru.md)

Prerequisites:

- [arduino-cli](https://arduino.github.io/arduino-cli/) 1.6.0 with the STM32F1 core 2022.9.26
- .NET Framework C# compiler (`csc.exe`, included with .NET Framework 4.x)

## Firmware

Run from the repository root after a normal `git clone` — the sketch (`.ino` + `pedal_*.h`) lives in the root folder itself, whatever the clone folder is named:

```powershell
arduino-cli compile --fqbn stm32duino:STM32F1:genericSTM32F103C:device_variant=STM32F103C8,upload_method=STLinkMethod,cpu_speed=speed_72mhz,opt=osstd --build-path <build-folder> .
```

Use `--build-path` (not `--output-dir`): the preflight gate needs `build.options.json` and `compile_commands.json` from a full build folder. See the [Update and flash guide](UPDATE_AND_FLASH_2.0.en.md) before flashing anything.

## Racing Pedals app

```powershell
.\build.bat            # builds PedalsConfig.exe in the repository root
.\build.bat <path>     # builds to the given output path
```

## Diagnostics

```powershell
tools\diagnostics\build.bat            # builds Diagnostics.exe
tools\diagnostics\build-tests.bat      # builds the Diagnostics test suite
```

## Tests

Firmware tests (host build, no hardware):

```powershell
c++ -std=c++11 tests/pedal_firmware_tests.cpp -o pedal_firmware_tests
.\pedal_firmware_tests.exe
```

Application and diagnostics test suites live in `tests/PedalsConfigTests.cs` and `tools/diagnostics/tests/DiagnosticsTests.cs`.
