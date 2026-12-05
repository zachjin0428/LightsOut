@echo off
cd /d "%~dp0"
if not exist "%~dp0LightsOut.exe" (
  echo LightsOut.exe not found.
  pause
  exit /b 1
)
start "" "%~dp0LightsOut.exe" --restore
