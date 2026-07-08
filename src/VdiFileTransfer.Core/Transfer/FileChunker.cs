using System.Buffers;
using System.Security.Cryptography;

namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// Reads a file in chunks, computing a full-file SHA-256 hash on-the-fly.
/// Uses ArrayPool to avoid GC pressure for large file transfers.
/// 
/// Thread-safe: each instance is intended for a single file operation.
/// </summary>
public sealed class FileChunker : IDisposable
{
    private readonly string _filePath;
    private readonly int _chunkSize;
    private readonly SHA256 _fullFileHasher;
    private FileStream? _fileStream;
    private bool _disposed;

    /// <summary>
    /// Total file size in bytes.
    /// </summary>
    public long FileSize { get; }

    /// <summary>
    /// Total number of chunks the file will be split into.
    /// </summary>
    public long TotalChunks { get; }

    /// <summary>
    /// The full-file SHA-256 hash. Available only after all chunks have been read.
    /// </summary>
    public string? FullFileHash { get; private set; }

    public FileChunker(string filePath, int chunkSize = Protocol.ProtocolConstants.DefaultChunkSize)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"File not found: {filePath}", filePath);

        _filePath = filePath;
        _chunkSize = chunkSize;
        _fullFileHasher = SHA256.Create();

        var fileInfo = new FileInfo(filePath);
        FileSize = fileInfo.Length;
        TotalChunks = (FileSize + chunkSize - 1) / chunkSize;
    }

    /// <summary>
    /// Computes the SHA-256 hash of the entire file before chunking begins.
    /// This is sent in the FileHeader so the receiver can verify after assembly.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The SHA-256 hash as a lowercase hex string.</returns>
    public async Task<string> ComputeFullFileHashAsync(CancellationToken cancellationToken = default)
    {
        using var hasher = SHA256.Create();
        using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 81920, useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 81920), cancellationToken)) > 0)
            {
                hasher.TransformBlock(buffer, 0, bytesRead, null, 0);
            }

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            FullFileHash = Convert.ToHexString(hasher.Hash!).ToLowerInvariant();
            return FullFileHash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Yields file chunks as an async enumerable.
    /// Each chunk includes a sequence number, the data, and the actual data length.
    /// Full-file SHA-256 is computed on-the-fly (no per-chunk hashing).
    /// </summary>
    /// <param name="startSequence">Starting sequence number (for resume support).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async IAsyncEnumerable<(long SequenceNumber, byte[] Data, int DataLength)>
        ReadChunksAsync(
            long startSequence = 0,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
    {
        _fileStream = new FileStream(_filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: _chunkSize, 
            FileOptions.SequentialScan | FileOptions.Asynchronous);

        // Seek to the resume position if needed
        if (startSequence > 0)
        {
            var seekPosition = startSequence * _chunkSize;
            _fileStream.Seek(seekPosition, SeekOrigin.Begin);
        }

        long sequenceNumber = startSequence;
        var buffer = ArrayPool<byte>.Shared.Rent(_chunkSize);

        try
        {
            int bytesRead;
            while ((bytesRead = await _fileStream.ReadAsync(
                buffer.AsMemory(0, _chunkSize), cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Update full-file hasher on-the-fly (only if starting from the beginning)
                if (startSequence == 0)
                {
                    _fullFileHasher.TransformBlock(buffer, 0, bytesRead, null, 0);
                }

                // We must copy the data because the buffer is pooled and will be reused
                var chunkData = new byte[bytesRead];
                Buffer.BlockCopy(buffer, 0, chunkData, 0, bytesRead);

                yield return (sequenceNumber, chunkData, bytesRead);
                sequenceNumber++;
            }

            // Finalize full-file hash (only if starting from the beginning)
            if (startSequence == 0)
            {
                _fullFileHasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                FullFileHash = Convert.ToHexString(_fullFileHasher.Hash!).ToLowerInvariant();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fileStream?.Dispose();
        _fullFileHasher.Dispose();
    }
}
