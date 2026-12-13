@echo off
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\update-local-ai.ps1" -Deploy
echo.
pause
