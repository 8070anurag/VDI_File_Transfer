# VDI File Transfer - Automated Test Matrix Script
# This script runs on the Host machine and tests sending files of various sizes.
# Ensure that:
# 1. The COM plugin is served/registered.
# 2. The Server is listening/running inside the VDI.

$ErrorActionPreference = "Stop"

$ClientExe = "d:\vdifile\publish\client\vdi-transfer-client.exe"
$TestDir = "d:\vdifile\test_files"
$DestDir = "C:\Users\Accops\Desktop\VdiTransfers" # VDI receive directory

# Create test folder
if (-not (Test-Path $TestDir)) {
    New-Item -ItemType Directory -Path $TestDir | Out-Null
}

$TestCases = @(
    @{ Name = "1KB";   Size = 1KB;   File = "test_1kb.bin" }
    @{ Name = "10KB";  Size = 10KB;  File = "test_10kb.bin" }
    @{ Name = "10MB";  Size = 10MB;  File = "test_10mb.bin" }
    @{ Name = "50MB";  Size = 50MB;  File = "test_50mb.bin" }
    @{ Name = "100MB"; Size = 100MB; File = "test_100mb.bin" }
    @{ Name = "1GB";   Size = 1GB;   File = "test_1gb.bin" }
)

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "     VDI File Transfer Automated Test Matrix" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "Generating test files (instantaneous allocation)..." -ForegroundColor Yellow

foreach ($tc in $TestCases) {
    $filePath = Join-Path $TestDir $tc.File
    if (-not (Test-Path $filePath) -or (Get-Item $filePath).Length -ne $tc.Size) {
        Write-Host "Creating $filePath ($($tc.Name))..." -ForegroundColor DarkGray
        $fs = [System.IO.File]::Create($filePath)
        $fs.SetLength($tc.Size)
        $fs.Close()
        $fs.Dispose()
    }
}
Write-Host "✓ Test files ready." -ForegroundColor Green
Write-Host ""

$Results = @()

foreach ($tc in $TestCases) {
    $filePath = Join-Path $TestDir $tc.File
    Write-Host "--------------------------------------------------" -ForegroundColor Yellow
    Write-Host "Running Test Case: $($tc.Name) ($($tc.Size) bytes)" -ForegroundColor Cyan
    Write-Host "--------------------------------------------------" -ForegroundColor Yellow

    $runs = @()
    for ($run = 1; $run -le 3; $run++) {
        Write-Host "  Run #$run..." -NoNewline -ForegroundColor White
        
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        # Run sender client
        $process = Start-Process -FilePath $ClientExe -ArgumentList "send", "`"$filePath`"", "`"$DestDir`"" -NoNewWindow -PassThru -Wait
        $sw.Stop()

        $duration = $sw.Elapsed.TotalSeconds
        $exitCode = $process.ExitCode

        if ($exitCode -eq 0) {
            $speed = ($tc.Size / 1MB) / $duration
            Write-Host " SUCCESS | Duration: $($duration.ToString("F3"))s | Speed: $($speed.ToString("F2")) MB/s" -ForegroundColor Green
            $runs += @{ Duration = $duration; Speed = $speed; Success = $true }
        } else {
            Write-Host " FAILED | Exit Code: $exitCode" -ForegroundColor Red
            $runs += @{ Duration = $duration; Speed = 0.0; Success = $false }
        }
        Start-Sleep -Milliseconds 500
    }

    # Calculate average
    $successRuns = $runs | Where-Object { $_.Success }
    if ($successRuns.Count -gt 0) {
        $avgDuration = ($successRuns | Measure-Object -Property Duration -Average).Average
        $avgSpeed = ($successRuns | Measure-Object -Property Speed -Average).Average
        $status = "PASS"
    } else {
        $avgDuration = 0.0
        $avgSpeed = 0.0
        $status = "FAIL"
    }

    $Results += [PSCustomObject]@{
        TestCase    = $tc.Name
        Size        = $tc.Size
        AvgDuration = "$($avgDuration.ToString("F2"))s"
        AvgSpeed    = "$($avgSpeed.ToString("F2")) MB/s"
        Status      = $status
    }
}

Write-Host "`n==================================================" -ForegroundColor Cyan
Write-Host "                 TEST SUMMARY" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan
$Results | Format-Table -AutoSize
