# VDI File Transfer — Virtual Channel

Bidirectional file transfer between a **Host machine** and a **VDI/RDP session** using RDP Dynamic Virtual Channels (DVC).

## Features

- **Bidirectional Transfer**: Send files Host → VDI and VDI → Host
- **Large File Support**: 1 KB to 5 GB, any file type
- **Multiple Concurrent Transfers**: Up to 4 simultaneous transfers
- **Integrity Verification**: SHA-256 per-chunk and full-file hashing
- **Resume on Reconnect**: Continues partial transfers after RDP disconnection
- **Flow Control**: Sliding window (8 chunks) prevents buffer overflow
- **Progress Reporting**: Real-time progress bar with speed and ETA
- **Directory Transfer**: Send entire directories in one command
- **Interactive Menu + CLI**: Works both interactively and via command line

## Architecture

```
┌─────────────────────┐                    ┌─────────────────────┐
│   HOST MACHINE      │    RDP Session     │      VDI            │
│                     │◄──────────────────►│                     │
│  vdi-transfer-      │   ACCOPS_FILETX    │   vdi-transfer      │
│  client.exe         │   (DVC Channel)    │   .exe              │
│                     │                    │                     │
│  COM Plugin for     │   32KB chunks      │   WTS API           │
│  mstsc.exe          │   SHA-256 hashed   │   P/Invoke          │
└─────────────────────┘                    └─────────────────────┘
```

## Quick Start

### 1. Build

```bash
dotnet build VdiFileTransfer.sln
```

Or use the build script:
```bash
scripts\build.bat
```

### 2. Register Client Plugin (One-time, Run as Admin)

On the **host machine**:
```bash
vdi-transfer-client.exe register
```

Or run `scripts\register-plugin.bat` as Administrator.

### 3. Transfer Files

**From VDI → Host:**
```bash
# Inside the VDI session:
vdi-transfer send C:\Report.pdf

# Or with a specific destination:
vdi-transfer send C:\Report.pdf D:\Downloads\
```

**From Host → VDI:**
```bash
# On the host machine:
vdi-transfer-client send C:\Documents\Data.xlsx

# Or with a specific destination:
vdi-transfer-client send C:\Documents\Data.xlsx D:\VdiDocuments\
```

**Send a Directory:**
```bash
vdi-transfer send-dir C:\ProjectFiles D:\Backup\
```

**Listen for Incoming Transfers:**
```bash
vdi-transfer listen D:\Downloads
```

### 4. Interactive Mode

Run either executable without arguments for the interactive menu:
```bash
vdi-transfer          # Inside VDI
vdi-transfer-client   # On host
```

## Wire Protocol

```
┌──────────┬──────────┬────────────────┬────────────┬──────────────┐
│ Version  │ MsgType  │   TransferId   │ PayloadLen │   Payload    │
│ (1 byte) │ (1 byte) │  (16 bytes)    │ (4 bytes)  │ (N bytes)    │
└──────────┴──────────┴────────────────┴────────────┴──────────────┘
```

### Transfer Flow

```
VDI Server                              Host Client
    │                                       │
    │─── FileRequest ──────────────────────►│
    │◄── FileRequestAck ───────────────────│
    │─── FileHeader (metadata, hash) ─────►│
    │◄── FileHeaderAck ───────────────────│
    │                                       │
    │─── FileChunk (seq=0, data, hash) ───►│
    │─── FileChunk (seq=1, data, hash) ───►│
    │◄── ChunkAck (seq=0) ────────────────│
    │─── FileChunk (seq=2, data, hash) ───►│
    │◄── ChunkAck (seq=1) ────────────────│
    │    ... (sliding window)               │
    │                                       │
    │─── TransferComplete (final hash) ───►│
    │◄── TransferCompleteAck ─────────────│
    │                                       │
```

## Project Structure

```
VdiFileTransfer.sln
├── src/
│   ├── VdiFileTransfer.Core/        # Shared protocol, models, chunking engine
│   ├── VdiFileTransfer.Server/      # Server-side (runs inside VDI)
│   └── VdiFileTransfer.Client/      # Client-side (COM plugin for host)
└── scripts/
    ├── build.bat                    # Build script
    ├── register-plugin.bat          # Register COM plugin (Admin)
    └── unregister-plugin.bat        # Unregister COM plugin (Admin)
```

## Requirements

- .NET 8.0 Runtime
- Windows (both host and VDI)
- Administrator privileges for plugin registration (one-time)
- Active RDP session (mstsc.exe)

## Troubleshooting

| Issue | Solution |
|---|---|
| "Failed to open DVC" | Ensure you're inside an RDP session and the client plugin is registered |
| "Access denied" on registration | Run `register-plugin.bat` as Administrator |
| Transfer stalls | Check RDP connection stability; the channel uses 30s timeout with 3 retries |
| Large file fails | Ensure enough disk space; temp files use `.vditmp` extension |
| Plugin not loaded by mstsc | Restart mstsc.exe after registration; check registry |

## License

Internal ACCOPS project — proprietary.
