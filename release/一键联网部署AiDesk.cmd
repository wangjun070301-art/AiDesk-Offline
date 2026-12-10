@echo off
setlocal
title AiDesk Online One-Click Installer
set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%"
echo ======================================================
echo   AiDesk Offline Assistant - One-Click Online Deploy
echo   Fetching latest installer (China CDN first)...
echo ======================================================

set "AIDESK_TARGET_DIR=%~dp0"
cd /d "%SystemDrive%\"

set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
set "CURL_EXE=%SystemRoot%\System32\curl.exe"
set "PS_SCRIPT=%TEMP%\AiDesk-Install-FromGitHub.ps1"
if exist "%PS_SCRIPT%" del /f /q "%PS_SCRIPT%" >nul 2>&1

set "URL_MS=https://www.modelscope.cn/models/makabakawangjun/AiDesk-Offline/resolve/master/Install-FromGitHub.ps1"
set "RAW_URL=https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/Install-FromGitHub.ps1"
set "URL_M1=https://ghfast.top/%RAW_URL%"
set "URL_M2=https://gh-proxy.com/%RAW_URL%"

call :TRY_DL "ModelScope China CDN" "%URL_MS%"
if %errorlevel%==0 goto RUN_PS

call :TRY_DL "Mirror 1 (ghfast.top)" "%URL_M1%"
if %errorlevel%==0 goto RUN_PS

call :TRY_DL "Mirror 2 (gh-proxy.com)" "%URL_M2%"
if %errorlevel%==0 goto RUN_PS

call :TRY_DL "GitHub Direct" "%RAW_URL%"
if %errorlevel%==0 goto RUN_PS

echo.
echo [ERROR] Failed to download installer from all mirrors.
echo Please check internet connection or campus network login.
pause
exit /b 1

:TRY_DL
echo Trying %~1...
if exist "%CURL_EXE%" (
  "%CURL_EXE%" -fsSL --connect-timeout 10 --max-time 25 -o "%PS_SCRIPT%" "%~2" 2>nul
) else (
  "%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -Command "[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; (New-Object Net.WebClient).DownloadFile('%~2','%PS_SCRIPT%')" 2>nul
)
if not exist "%PS_SCRIPT%" exit /b 1
"%SystemRoot%\System32\findstr.exe" /C:"FastRangeDownloader" "%PS_SCRIPT%" >nul 2>&1
if errorlevel 1 (
  del /f /q "%PS_SCRIPT%" >nul 2>&1
  exit /b 1
)
exit /b 0

:RUN_PS
"%SystemRoot%\System32\where.exe" pwsh >nul 2>&1
if %errorlevel%==0 (
  pwsh -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %*
) else (
  "%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %*
)

if errorlevel 1 (
  echo.
  echo [FAILED] Online deployment did not complete. Run this script again to resume.
  pause
  exit /b 1
)
echo.
pause
