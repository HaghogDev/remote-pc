@echo off
chcp 65001 >nul
if not exist "%~dp0install.ps1" (
  echo Спершу розпакуй увесь архів у папку, а тоді запусти install.cmd звідти.
  echo.
  pause
  exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
