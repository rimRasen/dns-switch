@echo off
rem Double-click to remove DNS Switch and restore your DNS settings (asks for administrator rights).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1"
pause
