@echo off
chcp 65001 >nul
setlocal EnableExtensions
cd /d "%~dp0.."

set "DRILL=%~dp0AeDrill\bin\Release\net10.0\AfterFX.exe"
set "CLI=memctl.exe"

echo.
echo ============================================================
echo   memctl 一键真机演练
echo ============================================================
echo.

if not exist "%DRILL%" (
  echo   [未完成] 还没编译插件。先在仓库根目录跑：
  echo            dotnet build ae-governor.slnx -c Release
  echo.
  pause
  exit /b 1
)
if not exist "%CLI%" set "CLI=memctl.cmd"
if not exist "%CLI%" (
  echo   [未完成] 找不到 memctl.exe，请把本目录放进已发布的便携包里再跑。
  echo.
  pause
  exit /b 1
)
set "WATCHEXE=%CD%\memctl.exe"
if not exist "%WATCHEXE%" set "WATCHEXE=%CD%\memctl.cmd"

echo   开始前请确认：真正的 After Effects 已完全退出。
echo   演练会起一个名为 AfterFX.exe 的模拟负载进程，
echo   让 memctl 按真实链路认出它、观察它、在黑匣子里记下介入。
echo.
set /p GO=   确认继续？输入 y 回车：
if /i not "%GO%"=="y" exit /b 0

echo.
echo   [1/4] 演练前状态
"%CLI%" status

echo.
echo   [2/4] 启动 memctl watch（后台）
set "WATCHPID="
for /f "delims=" %%P in ('powershell -NoProfile -Command "(Start-Process -FilePath '%WATCHEXE%' -ArgumentList 'watch' -WindowStyle Hidden -PassThru).Id"') do set "WATCHPID=%%P"
if not defined WATCHPID (
  echo   [未完成] watch 没起来。请手动另开窗口运行 memctl watch，然后直接跑：
  echo            "%DRILL%" --load --scenario=4k-quarter
  pause
  exit /b 1
)

echo.
echo   [3/4] 开始按曲线施加内存压力（Ctrl+C 可随时中止并释放）
"%DRILL%" --load --scenario=4k-quarter

echo.
echo   [4/4] 收尾
if defined WATCHPID taskkill /PID %WATCHPID% /F >nul 2>&1
"%CLI%" status
echo.
echo   黑匣子最近记录（看 [阶段] / [限额] / [效率] / [保护] 条目）：
"%CLI%" blackbox --tail=30
echo.
echo   想看推演版（不用 Windows、不用真跑内存）建一个窗口执行：
echo     "%DRILL%" --verify
echo.
pause
