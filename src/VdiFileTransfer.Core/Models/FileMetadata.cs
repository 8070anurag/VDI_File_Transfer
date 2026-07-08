namespace VdiFileTransfer.Core.Models;

/// <summary>
/// Metadata describing a file being transferred.
/// Sent as part of the FileHeader message during transfer negotiation.
/// </summary>
public sealed class FileMetadata
{
    /// <summary>
    /// Original file name (without directory path).
    /// </summary>
    public required string FileName { get; init; }

    /// <summary>
    /// File size in bytes.
    /// </summary>
    public required long FileSize { get; init; }

    /// <summary>
    /// SHA-256 hash of the complete file (hex string, lowercase).
    /// Computed before transfer begins; verified after all chunks are received.
    /// </summary>
    public required string Sha256Hash { get; init; }

    /// <summary>
    /// File creation timestamp (UTC).
    /// </summary>
    public DateTime CreatedUtc { get; init; }

    /// <summary>
    /// File last-modified timestamp (UTC).
    /// </summary>
    public DateTime ModifiedUtc { get; init; }

    /// <summary>
    /// Chunk size used for this transfer (in bytes).
    /// </summary>
    public int ChunkSize { get; init; } = Protocol.ProtocolConstants.DefaultChunkSize;

    /// <summary>
    /// Total number of chunks this file will be split into.
    /// </summary>
    public long TotalChunks => (FileSize + ChunkSize - 1) / ChunkSize;

    /// <summary>
    /// Human-readable file size (e.g., "1.5 GB", "256 KB").
    /// </summary>
    public string FormattedSize => FormatBytes(FileSize);

    /// <summary>
    /// Creates FileMetadata from an actual file on disk.
    /// </summary>
    /// <param name="filePath">Full path to the file.</param>
    /// <param name="sha256Hash">Pre-computed SHA-256 hash (hex string).</param>
    /// <returns>A new FileMetadata instance.</returns>
    public static FileMetadata FromFile(string filePath, string sha256Hash)
    {
        var fileInfo = new FileInfo(filePath);
        return new FileMetadata
        {
            FileName = fileInfo.Name,
            FileSize = fileInfo.Length,
            Sha256Hash = sha256Hash,
            CreatedUtc = fileInfo.CreationTimeUtc,
            ModifiedUtc = fileInfo.LastWriteTimeUtc,
        };
    }

    private static string FormatBytes(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int order = 0;
        double size = bytes;

        while (size >= 1024 && order < suffixes.Length - 1)
        {
            order++;
            size /= 1024;
        }

        return $"{size:0.##} {suffixes[order]}";
    }

    public override string ToString() =>
        $"{FileName} ({FormattedSize}) SHA256={Sha256Hash[..12]}...";
}
