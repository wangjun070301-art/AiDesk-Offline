@echo off
setlocal DisableDelayedExpansion
cd /d "%SystemDrive%\"
set "PYTHONDONTWRITEBYTECODE=1"
start "" "%~dp0AiDesk.exe"
