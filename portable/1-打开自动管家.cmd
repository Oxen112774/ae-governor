@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
set "MEMCTL_ROOT=%HERE%var"
set "EXE=%HERE%memctl-tray.exe"
if not exist "%EXE%" (
  echo 错误：没有找到 memctl-tray.exe，请确认整个文件夹完整解压后再使用。
  pause
  exit /b 1
)
tasklist /FI "IMAGENAME eq memctl-tray.exe" 2>nul | find /I "memctl-tray.exe" >nul
if %errorlevel%==0 (
  echo 管家已经在运行了，看屏幕右下角托盘图标，左键点它可以打开面板。
  timeout /t 3 >nul
  exit /b 0
)
start "" "%EXE%"
echo 已启动。看屏幕右下角托盘图标，左键点它可以打开面板，右键有更多选项。
echo 本窗口几秒后自动关闭。
timeout /t 3 >nul
