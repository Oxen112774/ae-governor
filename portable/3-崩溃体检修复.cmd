@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
set "MEMCTL_ROOT=%HERE%var"
set "EXE=%HERE%memctl.exe"
if not exist "%EXE%" (
  echo 错误：没有找到 memctl.exe，请确认整个文件夹完整解压后再使用。
  pause
  exit /b 1
)
echo 注意：请先把 AE 完全退出，再进行体检和修复。
echo.
"%EXE%" guard
echo.
set /p ANS=要自动修复上面标了「可自动修复」的项吗？输入 y 后回车，其他任意键直接关闭：
if /I "%ANS%"=="y" "%EXE%" guard --fix
echo.
pause
