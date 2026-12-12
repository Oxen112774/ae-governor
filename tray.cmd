@echo off
chcp 65001 >nul
setlocal
set "EXE=%~dp0memctl-tray.exe"
if not exist "%EXE%" (
  echo memctl-tray.exe not found next to this script.
  pause
  exit /b 1
)
start "" "%EXE%"
