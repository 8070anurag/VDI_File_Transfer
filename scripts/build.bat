@echo off
REM ============================================================
REM  VDI File Transfer — Build Script
REM ============================================================

echo.
echo   VDI File Transfer — Building Solution
echo   =======================================
echo.

cd /d "%~dp0.."

echo   [1/3] Restoring packages...
dotnet restore VdiFileTransfer.slnx
if %errorlevel% neq 0 goto :error

echo.
echo   [2/3] Building solution (Release)...
dotnet build VdiFileTransfer.slnx -c Release --no-restore
if %errorlevel% neq 0 goto :error

echo.
echo   [3/3] Publishing executables...
dotnet publish src\VdiFileTransfer.Server\VdiFileTransfer.Server.csproj -c Release -r win-x64 --self-contained true -o publish\server
dotnet publish src\VdiFileTransfer.Client\VdiFileTransfer.Client.csproj -c Release -r win-x64 --self-contained true -o publish\client

echo.
echo   ═══════════════════════════════════════
echo   ✓ BUILD SUCCESSFUL
echo   ═══════════════════════════════════════
echo.
echo   Server: publish\server\vdi-transfer.exe
echo   Client: publish\client\vdi-transfer-client.exe
echo.
echo   Next steps:
echo     1. publish\client\vdi-transfer-client.exe register
echo     2. publish\client\vdi-transfer-client.exe serve
echo     3. Open mstsc.exe and connect
echo.
goto :end

:error
echo.
echo   ✗ BUILD FAILED
echo.

:end
pause
