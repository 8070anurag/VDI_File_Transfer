# VDI File Transfer — Complete Demo Guide

This guide provides the exact step-by-step procedures to run the file transfer demo in both directions:
1. **Host-to-VDI Server** (sending files from your local machine to the VDI)
2. **VDI Server-to-Host** (sending files from the VDI back to your local machine)

---

## 🛠️ Step 0: Setup and Installation (One-Time Setup)

Before running the demo, ensure the optimized binaries are registered on your **Host machine**.

1. **Close all open Remote Desktop (RDP) windows.**
2. Open a PowerShell terminal on your **Host machine** (in the project root `D:\vdifile`) and register the updated COM plugin:
   ```powershell
   .\publish\client\vdi-transfer-client.exe register
   ```
3. Start the COM Bridge Server on your **Host machine**:
   ```powershell
   .\publish\client\vdi-transfer-client.exe serve
   ```
   *Keep this window running in the background.*

4. **Copy the server folder to the VDI session:**
   - On your Host machine, locate the folder: `D:\vdifile\publish\server\`
   - Copy the entire folder (or specifically the file `vdi-transfer.exe`).
   - Paste it inside your VDI session (for example, in a new folder on the C: drive like `C:\VdiServer\`).
   - **Note:** It is *critical* that the VDI runs this updated version of `vdi-transfer.exe`, otherwise the transfer will fail due to a protocol mismatch (since we removed chunk hashing).

---

## 💻 Scenario 1: Host to VDI Server (Upload)

This scenario demonstrates copying files from your local PC into the VDI session.

### 1. In the VDI Session:
Open a PowerShell terminal inside the VDI and start the receiver listener:
```powershell
# Run the receiver pointing to your desired desktop destination directory
C:\VdiServer\vdi-transfer.exe listen "C:\Users\Accops\Desktop\VdiTransfers"
```
*The server is now listening and waiting for files.*

### 2. On the Host Machine:
Open a new PowerShell terminal on your Host and send a file:
```powershell
# USAGE: .\vdi-transfer-client.exe send <local_file_path> <vdi_destination_directory>
.\publish\client\vdi-transfer-client.exe send "E:\your_large_file.zip" "C:\Users\Accops\Desktop\VdiTransfers"
```

### 3. What you will see:
- A progress bar will immediately start updating smoothly on the Host showing completion percentage, transfer speed (EMA smoothed), and accurate ETA.
- Upon completion, the VDI terminal will display:
  `✓ File received: your_large_file.zip`
- The file will be available under `C:\Users\Accops\Desktop\VdiTransfers` inside the VDI.

---

## 🖥️ Scenario 2: VDI Server to Host (Download)

This scenario demonstrates pulling files from the VDI session back onto your local PC.

### 1. On the Host Machine:
Open a PowerShell terminal on your Host and set it to receive mode:
```powershell
# Run the client in receive mode, pointing to your local destination folder
.\publish\client\vdi-transfer-client.exe receive "D:\Downloads\VdiTransfers"
```
*The Host client is now listening for incoming file pushes from the VDI.*

### 2. In the VDI Session:
Open a PowerShell terminal inside the VDI and send a file to the Host:
```powershell
# USAGE: vdi-transfer.exe send <vdi_file_path> <host_destination_directory>
C:\VdiServer\vdi-transfer.exe send "C:\Users\Accops\Desktop\VdiReport.xlsx" "D:\Downloads\VdiTransfers"
```

### 3. What you will see:
- The progress bar will update inside the VDI session terminal.
- Upon completion, the Host terminal will display:
  `✓ File received: VdiReport.xlsx`
- The file will be available under `D:\Downloads\VdiTransfers` on your Host machine.

---

## 📈 Running the Automated Test Matrix (Host to VDI)

To showcase transfer speeds across different sizes (1KB, 10KB, 10MB, 50MB, 100MB, 1GB) multiple times as requested by your manager:

1. **In the VDI Session**, ensure the listener is running:
   ```powershell
   C:\VdiServer\vdi-transfer.exe listen "C:\Users\Accops\Desktop\VdiTransfers"
   ```
2. **On the Host Machine**, open a new PowerShell window and run the automated test matrix script:
   ```powershell
   cd D:\vdifile
   .\test_transfer.ps1
   ```
3. **Outcome:** The script will automatically generate test files, execute 3 transfer runs for each size, calculate accurate average speeds, and print a summary table directly in the console.

---

## 📋 Troubleshooting & Log Verification

If you want to verify logs or if any pipeline error occurs:
- **Host logs:** A structured `vdi_transfer.log` is generated next to `vdi-transfer-client.exe` in `d:\vdifile\publish\client\vdi_transfer.log` showing timestamps, speeds, and SHA-256 verifications.
- **VDI Server logs:** Located in `vdi_transfer.log` next to `vdi-transfer.exe` in the VDI folder.
- **COM Debug logs:** Located at `d:\vdifile\vdi_plugin_debug.log` on the Host for low-level virtual channel writes and connection status tracing.
