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
"%EXE%" preflight
echo.
echo 结果看上面：显示"可以开渲"就放心渲；出现红色"阻断"先按提示处理，不然渲染大概率中途失败。
pause
