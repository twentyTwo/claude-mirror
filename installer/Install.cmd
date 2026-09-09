@echo off
rem Double-clickable installer entry point: runs Install.ps1 with script
rem execution enabled for this process only.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
