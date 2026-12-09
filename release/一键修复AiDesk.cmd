@echo off
setlocal
set "AIDESK_REPAIR_DIR=%~dp0"
set "PS_SCRIPT=%~dp0Repair-AiDesk.ps1"
if not exist "%PS_SCRIPT%" set "PS_SCRIPT=%~dp0AiDesk\Repair-AiDesk.ps1"
cd /d "%SystemDrive%\"
title AiDesk One-Click Repair Tool
echo ============================================================
echo   AiDesk Offline AI Assistant - One-Click Repair
echo   Initializing diagnostic engine, please wait...
echo ============================================================
if not exist "%PS_SCRIPT%" (
    echo [INFO] Local Repair-AiDesk.ps1 not found, fetching latest repair script...
    set "PS_SCRIPT=%TEMP%\Repair-AiDesk.ps1"
    curl.exe -sSL --max-time 12 "https://ghfast.top/https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/Repair-AiDesk.ps1" -o "%TEMP%\Repair-AiDesk.ps1"
    if not exist "%TEMP%\Repair-AiDesk.ps1" (
        curl.exe -sSL --max-time 12 "https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/Repair-AiDesk.ps1" -o "%TEMP%\Repair-AiDesk.ps1"
    )
)
if not exist "%PS_SCRIPT%" (
    echo [ERROR] Repair-AiDesk.ps1 not found and offline download failed!
    pause
    exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%"
exit /b %ERRORLEVEL%
