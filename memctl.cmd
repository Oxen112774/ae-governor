@echo off
chcp 65001 >nul
setlocal
set "EXE=%~dp0memctl.exe"
if not exist "%EXE%" (
  echo memctl.exe not found next to this script.
  pause
  exit /b 1
)
if "%~1"=="" (
  "%EXE%" status
) else (
  "%EXE%" %*
)
echo.
pause
