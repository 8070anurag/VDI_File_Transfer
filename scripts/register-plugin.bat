@echo off
REM ============================================================
REM  VDI File Transfer — Register Client Plugin
REM  Per-user registration (no admin needed)
REM ============================================================

echo.
echo   VDI File Transfer — Plugin Registration
echo   ========================================
echo.

cd /d "%~dp0..\publish\client"

REM Register the COM plugin (LocalServer32 under HKCU)
vdi-transfer-client.exe register

echo.
pause
