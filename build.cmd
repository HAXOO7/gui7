@echo off
rem Rebuild gui7.exe from src using the .NET Framework 4.8 C# compiler.
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo [!] .NET Framework 4.8 csc not found at %CSC%
  pause & exit /b 1
)
taskkill /f /im gui7.exe >nul 2>nul
"%CSC%" /nologo /utf8output /codepage:65001 /optimize+ /platform:anycpu /target:winexe ^
  "/out:%~dp0gui7.exe" ^
  "/win32manifest:%~dp0src\DesktopOrbit.manifest" ^
  "/win32icon:%~dp0src\DesktopOrbit.ico" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  %~dp0src\*.cs
if %ERRORLEVEL%==0 (
  echo [OK] Built gui7.exe
) else (
  echo [FAIL] Build failed (exit %ERRORLEVEL%)
)
pause
