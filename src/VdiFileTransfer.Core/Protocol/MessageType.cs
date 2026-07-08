namespace VdiFileTransfer.Core.Protocol;

/// <summary>
/// Defines all message types in the VDI file transfer wire protocol.
/// Each message sent over the DVC is tagged with one of these types.
/// </summary>
public enum MessageType : byte
{
    /// <summary>
    /// Initiates a file transfer. Contains direction and file metadata.
    /// Sent by the side that wants to start a transfer.
    /// </summary>
    FileRequest = 0x01,

    /// <summary>
    /// File metadata header: name, size, SHA-256 hash, timestamps.
    /// Sent after FileRequest is acknowledged.
    /// </summary>
    FileHeader = 0x02,

    /// <summary>
    /// A chunk of file data with sequence number and per-chunk hash.
    /// </summary>
    FileChunk = 0x03,

    /// <summary>
    /// Acknowledgment of a received chunk or group of chunks.
    /// Used for flow control (sliding window).
    /// </summary>
    ChunkAck = 0x04,

    /// <summary>
    /// Signals that all chunks have been sent. Contains final SHA-256 hash
    /// for full-file verification.
    /// </summary>
    TransferComplete = 0x05,

    /// <summary>
    /// Error message with error code and description.
    /// </summary>
    Error = 0x06,

    /// <summary>
    /// Request to cancel an in-progress transfer.
    /// </summary>
    CancelTransfer = 0x07,

    /// <summary>
    /// Keep-alive ping. The other side must respond with Pong.
    /// </summary>
    Ping = 0x08,

    /// <summary>
    /// Response to a Ping message.
    /// </summary>
    Pong = 0x09,

    /// <summary>
    /// Resume request — sent after reconnection to continue a partial transfer.
    /// Contains the transfer ID and last acknowledged chunk sequence number.
    /// </summary>
    ResumeRequest = 0x0A,

    /// <summary>
    /// Response to ResumeRequest — confirms the resume point or rejects.
    /// </summary>
    ResumeResponse = 0x0B,

    /// <summary>
    /// Acknowledgment of FileRequest — indicates the receiver is ready.
    /// </summary>
    FileRequestAck = 0x0C,

    /// <summary>
    /// Acknowledgment of FileHeader — indicates the receiver accepted metadata.
    /// </summary>
    FileHeaderAck = 0x0D,

    /// <summary>
    /// Acknowledgment of TransferComplete — final verification passed on receiver side.
    /// </summary>
    TransferCompleteAck = 0x0E,
}

/// <summary>
/// Direction of a file transfer.
/// </summary>
public enum TransferDirection : byte
{
    /// <summary>
    /// File flows from VDI server to host client.
    /// </summary>
    ServerToClient = 0x01,

    /// <summary>
    /// File flows from host client to VDI server.
    /// </summary>
    ClientToServer = 0x02,
}

/// <summary>
/// Error codes for the Error message type.
/// </summary>
public enum TransferErrorCode : ushort
{
    None = 0,
    Unknown = 1,
    FileNotFound = 2,
    AccessDenied = 3,
    DiskFull = 4,
    FileTooLarge = 5,
    HashMismatch = 6,
    Timeout = 7,
    ChannelDisconnected = 8,
    MaxConcurrentTransfersReached = 9,
    InvalidMessage = 10,
    TransferCancelled = 11,
    ResumeNotSupported = 12,
    ResumeDataCorrupted = 13,
    ProtocolVersionMismatch = 14,
    ChannelBusy = 15,
}
