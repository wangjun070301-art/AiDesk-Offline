@echo off
setlocal
cd /d "%~dp0"
where pwsh >nul 2>&1
if %errorlevel%==0 (
  pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0Deploy-AiDesk.ps1"
) else (
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Deploy-AiDesk.ps1"
)
if errorlevel 1 (
  echo.
  echo Deployment failed. See the error above; run this file again to resume.
  pause
  exit /b 1
)
echo.
echo Deployment complete. Start AiDesk-MinerU-Compact\START.cmd to use it offline.
pause
