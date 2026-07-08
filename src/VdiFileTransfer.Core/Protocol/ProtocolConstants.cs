namespace VdiFileTransfer.Core.Protocol;

/// <summary>
/// Constants defining the virtual channel protocol parameters.
/// </summary>
public static class ProtocolConstants
{
    /// <summary>
    /// The RDP Dynamic Virtual Channel name registered with mstsc.exe.
    /// Must match between server and client exactly.
    /// </summary>
    public const string ChannelName = "ACCOPS_FILETX";

    /// <summary>
    /// Protocol version for compatibility negotiation.
    /// </summary>
    public const byte ProtocolVersion = 1;

    /// <summary>
    /// Default chunk size for file data (60 KB).
    /// Fits within the 64 KB DVC frame with room for protocol headers.
    /// Larger chunks = fewer round trips = higher throughput.
    /// </summary>
    public const int DefaultChunkSize = 61_440;

    /// <summary>
    /// Maximum allowed chunk size (64 KB). DVC upper limit.
    /// </summary>
    public const int MaxChunkSize = 65_536;

    /// <summary>
    /// Maximum supported file size (5 GB).
    /// </summary>
    public const long MaxFileSize = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// Sliding window size — number of chunks sent before requiring acknowledgment.
    /// With 60 KB chunks, 128 in-flight = ~7.6 MB pipeline.
    /// Balances throughput vs. RDP bandwidth sharing.
    /// </summary>
    public const int SlidingWindowSize = 128;

    /// <summary>
    /// How often the receiver sends a cumulative acknowledgment (in chunks).
    /// </summary>
    public const int AckInterval = 16;

    /// <summary>
    /// Timeout in milliseconds for waiting on a chunk acknowledgment.
    /// </summary>
    public const int AckTimeoutMs = 30_000;

    /// <summary>
    /// Maximum retry count for a single chunk before failing the transfer.
    /// </summary>
    public const int MaxChunkRetries = 3;

    /// <summary>
    /// Keep-alive ping interval in milliseconds.
    /// Less frequent during active transfers to reduce overhead.
    /// </summary>
    public const int PingIntervalMs = 15_000;

    /// <summary>
    /// File extension for in-progress temporary files.
    /// </summary>
    public const string TempFileExtension = ".vditmp";

    /// <summary>
    /// File extension for resume manifest files.
    /// </summary>
    public const string ResumeManifestExtension = ".vdiresume";

    /// <summary>
    /// Maximum number of concurrent file transfers.
    /// </summary>
    public const int MaxConcurrentTransfers = 1;

    /// <summary>
    /// Read timeout for WTS channel operations in milliseconds.
    /// </summary>
    public const uint WtsReadTimeoutMs = 5_000;

    /// <summary>
    /// Maximum message header size (Version + Type + TransferId + PayloadLength).
    /// </summary>
    public const int MessageHeaderSize = 1 + 1 + 16 + 4; // 22 bytes
}
