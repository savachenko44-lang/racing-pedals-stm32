@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo .NET Framework C# compiler not found.
  popd
  exit /b 1
)
set "OUTPUT=%~1"
if not defined OUTPUT set "OUTPUT=PedalsConfig.exe"
"%CSC%" /nologo /optimize+ /target:winexe "/out:%OUTPUT%" /win32icon:PedalsConfig.ico /win32manifest:app.manifest ^
  /resource:design\v1.2\app_icon.png,RacingPedals.AppIcon.png ^
  /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll ^
  PedalsConfig.cs PedalsConfig.Visuals.cs PedalsConfig.Dialogs.cs PedalsConfig.CalibrationUi.cs
set "RESULT=%ERRORLEVEL%"
popd
exit /b %RESULT%
