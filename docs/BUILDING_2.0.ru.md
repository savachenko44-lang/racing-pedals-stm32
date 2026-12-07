# Сборка из исходников

[English version](BUILDING_2.0.en.md)

Предпосылки:

- [arduino-cli](https://arduino.github.io/arduino-cli/) 1.6.0 с ядром STM32F1 2022.9.26
- компилятор C# из .NET Framework (`csc.exe`, входит в .NET Framework 4.x)

## Прошивка

Запускайте из корня репозитория после обычного `git clone` — скетч (`.ino` и `pedal_*.h`) лежит прямо в корневой папке, как бы ни назывался каталог клона:

```powershell
arduino-cli compile --fqbn stm32duino:STM32F1:genericSTM32F103C:device_variant=STM32F103C8,upload_method=STLinkMethod,cpu_speed=speed_72mhz,opt=osstd --build-path <build-folder> .
```

Используйте `--build-path` (не `--output-dir`): preflight-проверке нужны `build.options.json` и `compile_commands.json` из полной папки сборки. Перед прошивкой прочитайте [руководство по обновлению и прошивке](UPDATE_AND_FLASH_2.0.ru.md).

## Приложение Racing Pedals

```powershell
.\build.bat            # собирает PedalsConfig.exe в корне репозитория
.\build.bat <path>     # собирает по указанному выходному пути
```

## Diagnostics

```powershell
tools\diagnostics\build.bat            # собирает Diagnostics.exe
tools\diagnostics\build-tests.bat      # собирает тестовый набор Diagnostics
```

## Тесты

Тесты прошивки (сборка на хосте, железо не нужно):

```powershell
c++ -std=c++11 tests/pedal_firmware_tests.cpp -o pedal_firmware_tests
.\pedal_firmware_tests.exe
```

Тестовые наборы приложения и Diagnostics лежат в `tests/PedalsConfigTests.cs` и `tools/diagnostics/tests/DiagnosticsTests.cs`.
