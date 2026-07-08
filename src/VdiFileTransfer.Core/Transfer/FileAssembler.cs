using System.Security.Cryptography;

namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// Reassembles file chunks received over the virtual channel into a complete file.
/// Writes to a temporary file (.vditmp), verifies integrity, then renames to final path.
/// 
/// Computes a streaming SHA-256 hash of all received data on-the-fly for verification
/// at finalization (no per-chunk hashing overhead).
/// 
/// Supports resume: can continue writing from a specific sequence number.
/// </summary>
public sealed class FileAssembler : IDisposable
{
    private readonly string _tempFilePath;
    private readonly string _finalFilePath;
    private readonly long _expectedFileSize;
    private readonly string _expectedSha256Hash;
    private readonly int _chunkSize;
    private readonly string _resumeDirectory;
    private FileStream? _outputStream;
    private SHA256? _streamingHasher;
    private bool _disposed;
    private long _bytesWritten;
    private long _lastWrittenSequence = -1;
    private int _unflushedChunks;

    /// <summary>
    /// Number of chunks to accumulate before flushing to disk.
    /// Reduces disk I/O syscalls dramatically for large transfers.
    /// </summary>
    private const int FlushInterval = 64;

    /// <summary>
    /// Number of bytes written so far.
    /// </summary>
    public long BytesWritten => _bytesWritten;

    /// <summary>
    /// Last written sequence number.
    /// </summary>
    public long LastWrittenSequence => _lastWrittenSequence;

    /// <summary>
    /// Creates a new FileAssembler.
    /// </summary>
    /// <param name="destinationDir">Directory where the final file will be placed.</param>
    /// <param name="fileName">Original file name.</param>
    /// <param name="expectedFileSize">Expected total file size.</param>
    /// <param name="expectedSha256Hash">Expected full-file SHA-256 hash.</param>
    /// <param name="chunkSize">Chunk size for this transfer.</param>
    /// <param name="transferId">Transfer ID (used for temp file naming).</param>
    public FileAssembler(
        string destinationDir,
        string fileName,
        long expectedFileSize,
        string expectedSha256Hash,
        int chunkSize,
        Guid transferId)
    {
        _expectedFileSize = expectedFileSize;
        _expectedSha256Hash = expectedSha256Hash;
        _chunkSize = chunkSize;
        _resumeDirectory = destinationDir;

        Directory.CreateDirectory(destinationDir);

        _finalFilePath = Path.Combine(destinationDir, fileName);
        _tempFilePath = Path.Combine(destinationDir,
            $"{transferId:N}{Protocol.ProtocolConstants.TempFileExtension}");
    }

    /// <summary>
    /// Opens the temp file for writing. Call this before writing chunks.
    /// </summary>
    /// <param name="resumeFromSequence">If resuming, the sequence to resume from. 
    /// The temp file must already contain data up to this point.</param>
    public void Open(long resumeFromSequence = 0)
    {
        // Create the streaming hasher for on-the-fly verification
        _streamingHasher = SHA256.Create();

        if (resumeFromSequence > 0 && File.Exists(_tempFilePath))
        {
            // Resuming — open existing temp file for appending
            _outputStream = new FileStream(_tempFilePath, FileMode.Open, FileAccess.Write,
                FileShare.None, bufferSize: _chunkSize * 4, FileOptions.SequentialScan);
            _outputStream.Seek(0, SeekOrigin.End);
            _bytesWritten = _outputStream.Length;
            _lastWrittenSequence = resumeFromSequence - 1;
        }
        else
        {
            // New transfer — create fresh temp file
            _outputStream = new FileStream(_tempFilePath, FileMode.Create, FileAccess.Write,
                FileShare.None, bufferSize: _chunkSize * 4, FileOptions.SequentialScan);
            _bytesWritten = 0;
            _lastWrittenSequence = -1;
        }
    }

    /// <summary>
    /// Writes a chunk to the temp file and feeds data into the streaming SHA-256 hasher.
    /// No per-chunk hash verification — integrity is verified at finalization.
    /// </summary>
    /// <param name="sequenceNumber">Chunk sequence number.</param>
    /// <param name="data">Chunk data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the chunk was written successfully.</returns>
    public async Task<bool> WriteChunkAsync(
        long sequenceNumber, byte[] data,
        CancellationToken cancellationToken = default)
    {
        if (_outputStream == null)
            throw new InvalidOperationException("FileAssembler not opened. Call Open() first.");

        // Skip duplicate chunks (idempotent)
        if (sequenceNumber <= _lastWrittenSequence)
            return true;

        // Ensure chunks arrive in order
        if (sequenceNumber != _lastWrittenSequence + 1)
        {
            throw new InvalidOperationException(
                $"Out-of-order chunk. Expected sequence {_lastWrittenSequence + 1}, got {sequenceNumber}.");
        }

        await _outputStream.WriteAsync(data, cancellationToken);

        // Feed the streaming hasher
        _streamingHasher?.TransformBlock(data, 0, data.Length, null, 0);

        _bytesWritten += data.Length;
        _lastWrittenSequence = sequenceNumber;

        // Periodic flush instead of per-chunk flush
        _unflushedChunks++;
        if (_unflushedChunks >= FlushInterval)
        {
            await _outputStream.FlushAsync(cancellationToken);
            _unflushedChunks = 0;
        }

        return true;
    }

    /// <summary>
    /// Finalizes the transfer: verifies full-file integrity and renames temp → final.
    /// Uses the on-the-fly streaming hash if available, otherwise recomputes from disk.
    /// </summary>
    /// <returns>True if verification passed and file was moved to final location.</returns>
    public async Task<bool> FinalizeAsync(string expectedSha256Hash = "", CancellationToken cancellationToken = default)
    {
        if (_outputStream == null)
            throw new InvalidOperationException("FileAssembler not opened.");

        // Close the output stream before verification
        await _outputStream.FlushAsync(cancellationToken);
        _outputStream.Close();
        _outputStream.Dispose();
        _outputStream = null;

        // Verify file size
        var fileInfo = new FileInfo(_tempFilePath);
        if (fileInfo.Length != _expectedFileSize)
        {
            throw new InvalidDataException(
                $"File size mismatch. Expected: {_expectedFileSize}, Got: {fileInfo.Length}");
        }

        // Finalize the streaming hash
        var targetHash = string.IsNullOrEmpty(expectedSha256Hash) ? _expectedSha256Hash : expectedSha256Hash;

        string actualHash;
        if (_streamingHasher != null)
        {
            _streamingHasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            actualHash = Convert.ToHexString(_streamingHasher.Hash!).ToLowerInvariant();
            _streamingHasher.Dispose();
            _streamingHasher = null;
        }
        else
        {
            // Fallback: recompute from disk (for resume scenarios)
            actualHash = await ComputeFileHashAsync(_tempFilePath, cancellationToken);
        }

        if (!string.IsNullOrEmpty(targetHash) &&
            !string.Equals(actualHash, targetHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"File hash mismatch. Expected: {targetHash}, Got: {actualHash}");
        }

        // Move temp file to final destination
        // If the destination already exists, add a suffix
        var finalPath = GetUniqueFilePath(_finalFilePath);
        File.Move(_tempFilePath, finalPath, overwrite: false);

        // Clean up resume manifest
        return true;
    }

    /// <summary>
    /// Computes the SHA-256 hash of the partial temp file (for resume verification).
    /// </summary>
    public async Task<string> ComputePartialHashAsync(CancellationToken cancellationToken = default)
    {
        // Close the stream temporarily if open to avoid sharing violation during hashing
        var wasOpen = _outputStream != null;
        if (wasOpen)
        {
            await _outputStream!.FlushAsync(cancellationToken);
            _outputStream.Close();
            await _outputStream.DisposeAsync();
            _outputStream = null;
        }

        try
        {
            return await ComputeFileHashAsync(_tempFilePath, cancellationToken);
        }
        finally
        {
            if (wasOpen)
            {
                // Reopen the stream in append mode
                _outputStream = new FileStream(_tempFilePath, FileMode.Open, FileAccess.Write,
                    FileShare.None, bufferSize: _chunkSize * 4, FileOptions.SequentialScan);
                _outputStream.Seek(0, SeekOrigin.End);
            }
        }
    }

    /// <summary>
    /// Gets the temp file path.
    /// </summary>
    public string TempFilePath => _tempFilePath;

    /// <summary>
    /// Gets the final file path.
    /// </summary>
    public string FinalFilePath => _finalFilePath;

    /// <summary>
    /// Deletes the temp file (on failure/cancel).
    /// </summary>
    public void Cleanup()
    {
        try
        {
            _outputStream?.Dispose();
            _outputStream = null;
            _streamingHasher?.Dispose();
            _streamingHasher = null;
            if (File.Exists(_tempFilePath)) File.Delete(_tempFilePath);
        }
        catch { }
    }

    // ─── Private Helpers ──────────────────────────────────────────

    private static async Task<string> ComputeFileHashAsync(
        string filePath, CancellationToken cancellationToken)
    {
        using var hasher = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 81920, useAsync: true);

        var buffer = new byte[81920];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            hasher.TransformBlock(buffer, 0, bytesRead, null, 0);
        }

        hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(hasher.Hash!).ToLowerInvariant();
    }

    /// <summary>
    /// Generates a unique file path by appending (1), (2), etc. if the file exists.
    /// </summary>
    private static string GetUniqueFilePath(string filePath)
    {
        if (!File.Exists(filePath)) return filePath;

        var dir = Path.GetDirectoryName(filePath)!;
        var nameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
        var ext = Path.GetExtension(filePath);

        int counter = 1;
        string newPath;
        do
        {
            newPath = Path.Combine(dir, $"{nameWithoutExt} ({counter}){ext}");
            counter++;
        } while (File.Exists(newPath));

        return newPath;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _outputStream?.Dispose();
        _streamingHasher?.Dispose();
    }
}
