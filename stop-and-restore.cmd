@echo off
setlocal
title 停止并恢复桌面图标
set "EXE=%~dp0鬼7.exe"
set "PNAME=鬼7"
rem Ask the running app to stop the animation and restore icon positions itself.
if exist "%EXE%" (
  start /b "" "%EXE%" --exit
  rem give it a moment to restore, then continue
  timeout /t 3 /nobreak >nul
)
rem Hard-kill any process that is still running so the desktop is always clean.
taskkill /f /fi "imagename eq 鬼7.exe" >nul 2>nul
echo 完成。桌面图标应已回到原来的位置。
pause
