@echo off
setlocal
title AiDesk Portable Installer
echo ======================================================
echo   AiDesk Offline Assistant - Portable Fast Installer
echo   Initializing, please wait...
echo ======================================================

set "AIDESK_TARGET_DIR=%~dp0"
set "SCRIPT_PATH=%~dp0Install-PortableHere.ps1"
cd /d "%SystemDrive%\"
if exist "%SCRIPT_PATH%" goto RUN_PS

for /d %%D in ("D:\Codex\*") do (
  if exist "%%~D\release\Install-PortableHere.ps1" (
    set "SCRIPT_PATH=%%~D\release\Install-PortableHere.ps1"
    goto RUN_PS
  )
)

echo.
echo [ERROR] Install-PortableHere.ps1 not found!
echo Please make sure the source folder exists on this PC.
echo.
pause
exit /b 1

:RUN_PS
where pwsh >nul 2>&1
if %errorlevel%==0 (
  pwsh -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_PATH%" %*
) else (
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_PATH%" %*
)

if errorlevel 1 (
  echo.
  echo [FAILED] Installation did not complete. See message above.
  pause
  exit /b 1
)
echo.
pause
