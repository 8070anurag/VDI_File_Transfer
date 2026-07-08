using System.Threading.Channels;

namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// Structured file transfer logger that records transfer events to a log file.
/// Non-blocking: uses a background channel for writes so logging never slows transfers.
/// Thread-safe.
/// </summary>
public sealed class TransferLogger : IDisposable
{
    private readonly string _logPath;
    private readonly Channel<string> _logChannel;
    private readonly Task _writerTask;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    /// <summary>
    /// Creates a new TransferLogger that writes to the specified log file.
    /// </summary>
    /// <param name="logPath">Full path to the log file.</param>
    public TransferLogger(string logPath)
    {
        _logPath = logPath;
        _logChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _writerTask = Task.Run(() => WriteLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Creates a TransferLogger with a default log path next to the executable.
    /// </summary>
    public static TransferLogger CreateDefault()
    {
        var exeDir = AppDomain.CurrentDomain.BaseDirectory;
        var logPath = Path.Combine(exeDir, "vdi_transfer.log");
        return new TransferLogger(logPath);
    }

    /// <summary>
    /// Logs the start of a transfer.
    /// </summary>
    public void LogTransferStart(Guid transferId, string fileName, long fileSize, string direction)
    {
        var sizeStr = FormatSize(fileSize);
        Log($"TRANSFER_START | ID={transferId:N} | File={fileName} | Size={sizeStr} ({fileSize} bytes) | Direction={direction}");
    }

    /// <summary>
    /// Logs a progress milestone (25%, 50%, 75%).
    /// </summary>
    public void LogMilestone(Guid transferId, string fileName, int percent, double speedMBps, TimeSpan elapsed)
    {
        Log($"PROGRESS | ID={transferId:N} | File={fileName} | {percent}% complete | Speed={speedMBps:0.##} MB/s | Elapsed={elapsed:mm\\:ss}");
    }

    /// <summary>
    /// Logs the successful completion of a transfer.
    /// </summary>
    public void LogTransferComplete(Guid transferId, string fileName, long totalBytes, TimeSpan duration, double avgSpeedMBps, string sha256)
    {
        var sizeStr = FormatSize(totalBytes);
        Log($"TRANSFER_COMPLETE | ID={transferId:N} | File={fileName} | Size={sizeStr} | Duration={duration:mm\\:ss\\.fff} | AvgSpeed={avgSpeedMBps:0.##} MB/s | SHA256={sha256}");
    }

    /// <summary>
    /// Logs a transfer failure.
    /// </summary>
    public void LogTransferFailed(Guid transferId, string fileName, string error, long bytesTransferred, TimeSpan elapsed)
    {
        var sizeStr = FormatSize(bytesTransferred);
        Log($"TRANSFER_FAILED | ID={transferId:N} | File={fileName} | Error={error} | BytesTransferred={sizeStr} | Elapsed={elapsed:mm\\:ss}");
    }

    /// <summary>
    /// Logs a pipeline break or channel error.
    /// </summary>
    public void LogPipelineError(Guid transferId, string context, string error)
    {
        Log($"PIPELINE_ERROR | ID={transferId:N} | Context={context} | Error={error}");
    }

    /// <summary>
    /// Logs a general informational event.
    /// </summary>
    public void LogInfo(string message)
    {
        Log($"INFO | {message}");
    }

    /// <summary>
    /// Logs a warning.
    /// </summary>
    public void LogWarning(string message)
    {
        Log($"WARNING | {message}");
    }

    private void Log(string entry)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {entry}";
        _logChannel.Writer.TryWrite(line);
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            var reader = _logChannel.Reader;
            while (await reader.WaitToReadAsync(ct))
            {
                // Batch multiple entries for a single disk write
                var batch = new System.Text.StringBuilder();
                while (reader.TryRead(out var line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length > 0)
                {
                    try
                    {
                        await File.AppendAllTextAsync(_logPath, batch.ToString(), ct);
                    }
                    catch
                    {
                        // Don't let logging failures crash transfers
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024):0.##} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0.##} KB";
        return $"{bytes} B";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logChannel.Writer.TryComplete();
        _cts.Cancel();
        try { _writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
