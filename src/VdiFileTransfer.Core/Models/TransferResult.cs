namespace VdiFileTransfer.Core.Models;

/// <summary>
/// Result of a completed (or failed) file transfer operation.
/// </summary>
public sealed class TransferResult
{
    /// <summary>
    /// Whether the transfer completed successfully.
    /// </summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Unique identifier of the transfer.
    /// </summary>
    public Guid TransferId { get; init; }

    /// <summary>
    /// Total bytes transferred.
    /// </summary>
    public long BytesTransferred { get; init; }

    /// <summary>
    /// Total duration of the transfer.
    /// </summary>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// Average transfer speed in bytes per second.
    /// </summary>
    public double AverageSpeedBytesPerSecond =>
        Duration.TotalSeconds > 0 ? BytesTransferred / Duration.TotalSeconds : 0;

    /// <summary>
    /// Human-readable average speed (e.g., "12.5 MB/s").
    /// </summary>
    public string FormattedSpeed => FormatSpeed(AverageSpeedBytesPerSecond);

    /// <summary>
    /// Error message if the transfer failed. Null on success.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Error code if the transfer failed.
    /// </summary>
    public Protocol.TransferErrorCode ErrorCode { get; init; }

    /// <summary>
    /// Source file path (for logging/display).
    /// </summary>
    public string? SourcePath { get; init; }

    /// <summary>
    /// Destination file path (for logging/display).
    /// </summary>
    public string? DestinationPath { get; init; }

    /// <summary>
    /// Creates a success result.
    /// </summary>
    public static TransferResult Succeeded(
        Guid transferId, long bytesTransferred, TimeSpan duration,
        string? sourcePath = null, string? destinationPath = null)
    {
        return new TransferResult
        {
            Success = true,
            TransferId = transferId,
            BytesTransferred = bytesTransferred,
            Duration = duration,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
        };
    }

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    public static TransferResult Failed(
        Guid transferId, Protocol.TransferErrorCode errorCode, string errorMessage,
        long bytesTransferred = 0, TimeSpan duration = default)
    {
        return new TransferResult
        {
            Success = false,
            TransferId = transferId,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            BytesTransferred = bytesTransferred,
            Duration = duration,
        };
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024 * 1024)
            return $"{bytesPerSecond / (1024 * 1024 * 1024):0.##} GB/s";
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / (1024 * 1024):0.##} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:0.##} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }

    public override string ToString()
    {
        if (Success)
            return $"Transfer {TransferId:N} succeeded: {BytesTransferred:N0} bytes in {Duration.TotalSeconds:0.#}s ({FormattedSpeed})";
        return $"Transfer {TransferId:N} failed: {ErrorCode} — {ErrorMessage}";
    }
}
