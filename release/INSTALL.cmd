@echo off
setlocal DisableDelayedExpansion
cd /d "%SystemDrive%\"
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Deploy-Offline.ps1"
if errorlevel 1 (
  echo Installation failed. Check the error above.
  pause
  exit /b 1
)
pause
