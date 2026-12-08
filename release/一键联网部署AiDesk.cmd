@echo off
setlocal
title AiDesk Online One-Click Installer
echo ======================================================
echo   AiDesk Offline Assistant - GitHub One-Click Deploy
echo   Fetching latest installer from GitHub...
echo ======================================================

set "AIDESK_TARGET_DIR=%~dp0"
cd /d "%SystemDrive%\"

set "PS_SCRIPT=%TEMP%\AiDesk-Install-FromGitHub.ps1"
set "RAW_URL=https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/Install-FromGitHub.ps1"

curl.exe -fsSL --connect-timeout 10 --max-time 25 -o "%PS_SCRIPT%" "%RAW_URL%" 2>nul
if %errorlevel%==0 goto RUN_PS

echo Direct GitHub slow/unreachable, trying mirror 1...
curl.exe -fsSL --connect-timeout 10 --max-time 25 -o "%PS_SCRIPT%" "https://gh-proxy.com/%RAW_URL%" 2>nul
if %errorlevel%==0 goto RUN_PS

echo Trying mirror 2...
curl.exe -fsSL --connect-timeout 10 --max-time 25 -o "%PS_SCRIPT%" "https://ghfast.top/%RAW_URL%" 2>nul
if %errorlevel%==0 goto RUN_PS

echo.
echo [ERROR] Failed to download installer from GitHub. Please check internet connection.
pause
exit /b 1

:RUN_PS
where pwsh >nul 2>&1
if %errorlevel%==0 (
  pwsh -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %*
) else (
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %*
)

if errorlevel 1 (
  echo.
  echo [FAILED] Online deployment did not complete. Run this script again to resume.
  pause
  exit /b 1
)
echo.
pause
