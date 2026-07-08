@echo off
REM ============================================================
REM  VDI File Transfer — Unregister Client Plugin
REM ============================================================

echo.
echo   VDI File Transfer — Plugin Unregistration
echo   ==========================================
echo.

cd /d "%~dp0..\publish\client"

REM Unregister the COM plugin (removes HKCU registry keys)
vdi-transfer-client.exe unregister

echo.
pause
