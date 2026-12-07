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
if not defined OUTPUT set "OUTPUT=tests\DiagnosticsTests.exe"
"%CSC%" /nologo /optimize+ /codepage:65001 /target:exe /main:RacingPedals.Diagnostics.Tests.TestProgram "/out:%OUTPUT%" ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  DiagCore.cs Transport.cs TelemetryReader.cs Recorder.cs PlotData.cs SignalPlot.cs ^
  HidChecker.cs Exercises.cs CountdownSignal.cs RecordingGate.cs Diagnostics.cs tests\DiagnosticsTests.cs
set "RESULT=%ERRORLEVEL%"
popd
exit /b %RESULT%
