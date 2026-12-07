@echo off
setlocal
set "APP=%~dp0PedalsConfig.exe"
if not exist "%APP%" (
  echo Racing Pedals 2.0.0: PedalsConfig.exe not found next to run.bat.
  exit /b 1
)
start "Racing Pedals 2.0.0" /d "%~dp0." "%APP%"
exit /b %ERRORLEVEL%
