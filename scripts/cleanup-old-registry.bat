@echo off
REM ============================================================
REM  Clean up old HKLM registrations — Run as Administrator
REM ============================================================

echo.
echo   Cleaning up old InProcServer32 registrations...
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo   [ERROR] This script requires Administrator privileges.
    echo   Right-click and select "Run as administrator".
    pause
    exit /b 1
)

reg delete "HKLM\SOFTWARE\Microsoft\Terminal Server Client\Default\AddIns\VdiFileTransfer" /f
reg delete "HKLM\Software\Classes\CLSID\{B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D01}" /f

echo.
echo   ✓ Old HKLM registrations removed.
echo   Now close mstsc.exe and reconnect.
echo.
pause
