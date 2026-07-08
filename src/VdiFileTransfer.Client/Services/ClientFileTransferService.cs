using System.Collections.Concurrent;
using VdiFileTransfer.Core.Models;
using VdiFileTransfer.Core.Protocol;
using VdiFileTransfer.Core.Transfer;

namespace VdiFileTransfer.Client.Services;

/// <summary>
/// Client-side file transfer orchestrator.
/// Mirrors the server-side FileTransferService but operates through
/// the COM DVC plugin instead of WTS API.
/// </summary>
internal sealed class ClientFileTransferService : IDisposable
{
    private readonly ClientChannelService _channelService;
    private readonly ConcurrentDictionary<Guid, TransferSession> _activeSessions = new();
    private readonly ConcurrentDictionary<Guid, FileAssembler> _assemblers = new();
    private readonly SemaphoreSlim _transferSemaphore = new(1, 1);
    private readonly TransferLogger _logger;
    private readonly HashSet<int> _loggedMilestones = new();
    private int _queuedCount;
    private string _defaultReceiveDir;
    private bool _disposed;

    /// <summary>
    /// Fired when a transfer completes.
    /// </summary>
    public event Action<TransferResult>? TransferCompleted;

    /// <summary>
    /// Fired when progress is updated.
    /// </summary>
    public event Action<TransferProgress>? ProgressUpdated;

    public ClientFileTransferService(ClientChannelService channelService, string defaultReceiveDir)
    {
        _channelService = channelService;
        _defaultReceiveDir = defaultReceiveDir;
        _logger = TransferLogger.CreateDefault();

        // Register handlers
        _channelService.RegisterHandler(MessageType.FileRequest, HandleFileRequestAsync);
        _channelService.RegisterHandler(MessageType.FileRequestAck, HandleFileRequestAckAsync);
        _channelService.RegisterHandler(MessageType.FileHeader, HandleFileHeaderAsync);
        _channelService.RegisterHandler(MessageType.FileHeaderAck, HandleFileHeaderAckAsync);
        _channelService.RegisterHandler(MessageType.FileChunk, HandleFileChunkAsync);
        _channelService.RegisterHandler(MessageType.ChunkAck, HandleChunkAckAsync);
        _channelService.RegisterHandler(MessageType.TransferComplete, HandleTransferCompleteAsync);
        _channelService.RegisterHandler(MessageType.TransferCompleteAck, HandleTransferCompleteAckAsync);
        _channelService.RegisterHandler(MessageType.CancelTransfer, HandleCancelTransferAsync);
        _channelService.RegisterHandler(MessageType.Error, HandleErrorAsync);
    }

    /// <summary>
    /// Sends a file from the host to the VDI.
    /// </summary>
    public async Task<TransferResult> SendFileAsync(
        string filePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            return TransferResult.Failed(Guid.Empty, TransferErrorCode.FileNotFound,
                $"File not found: {filePath}");

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length > ProtocolConstants.MaxFileSize)
            return TransferResult.Failed(Guid.Empty, TransferErrorCode.FileTooLarge,
                "File exceeds maximum size.");

        var position = Interlocked.Increment(ref _queuedCount);
        if (position > 1)
        {
            Console.WriteLine($"  [Queue] Active transfer in progress. File '{fileInfo.Name}' is queued at position {position - 1}...");
        }

        int retryAttempt = 0;
        const int maxRetries = 15;

        while (true)
        {
            try
            {
                await _transferSemaphore.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Decrement(ref _queuedCount);
                return TransferResult.Failed(Guid.Empty, TransferErrorCode.TransferCancelled, "Transfer cancelled.");
            }

            var transferId = Guid.NewGuid();
            var session = new TransferSession(transferId, TransferDirection.ClientToServer)
            {
                SourcePath = filePath,
                DestinationPath = destinationPath,
            };
            _activeSessions[transferId] = session;
            _loggedMilestones.Clear();

            try
            {
                session.TransitionTo(TransferState.Negotiating);
                _logger.LogTransferStart(transferId, fileInfo.Name, fileInfo.Length, "Host → VDI");

                // Send FileRequest
                var requestPayload = MessageSerializer.BuildFileRequestPayload(
                    TransferDirection.ClientToServer, fileInfo.Name, fileInfo.Length, destinationPath);
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.FileRequest, transferId, requestPayload),
                    cancellationToken);

                // Wait for ACK
                await WaitForStateAsync(session, TransferState.Transferring,
                    TimeSpan.FromSeconds(15), cancellationToken);

                if (session.State == TransferState.Failed)
                {
                    if (session.LastErrorCode == TransferErrorCode.ChannelBusy || 
                        session.LastErrorCode == TransferErrorCode.MaxConcurrentTransfersReached)
                    {
                        _activeSessions.TryRemove(transferId, out _);
                        session.Dispose();
                        _transferSemaphore.Release();

                        retryAttempt++;
                        if (retryAttempt >= maxRetries)
                        {
                            Interlocked.Decrement(ref _queuedCount);
                            _logger.LogTransferFailed(transferId, fileInfo.Name, "Channel remains busy", 0, TimeSpan.Zero);
                            return TransferResult.Failed(Guid.Empty, TransferErrorCode.Timeout,
                                "Failed to initiate transfer: Channel remains busy.");
                        }

                        var delayMs = Random.Shared.Next(1000, 2500);
                        Console.WriteLine($"  [Busy] Channel is busy. Retrying in {delayMs} ms (Attempt {retryAttempt}/{maxRetries})...");
                        await Task.Delay(delayMs, cancellationToken);
                        continue;
                    }

                    Interlocked.Decrement(ref _queuedCount);
                    _logger.LogTransferFailed(transferId, fileInfo.Name, "Request rejected", 0, TimeSpan.Zero);
                    return session.ToResult("Request rejected.");
                }

                // Hash and send file
                using var chunker = new FileChunker(filePath);
                string fullHash = string.Empty;
                if (session.NextSendSequence > 0)
                {
                    // Resuming — compute upfront hash for verification/manifest matching
                    fullHash = await chunker.ComputeFullFileHashAsync(cancellationToken);
                }

                var headerPayload = MessageSerializer.BuildFileHeaderPayload(
                    fileInfo.Name, fileInfo.Length, fullHash,
                    fileInfo.CreationTimeUtc, fileInfo.LastWriteTimeUtc,
                    ProtocolConstants.DefaultChunkSize);
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.FileHeader, transferId, headerPayload),
                    cancellationToken);

                // Wait for the server to acknowledge the header and open the assembler
                using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
                {
                    try
                    {
                        await session.HeaderAckSource.Task.WaitAsync(linkedCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (timeoutCts.IsCancellationRequested)
                            throw new TimeoutException("Timed out waiting for server to acknowledge file header.");
                        throw;
                    }
                }

                session.FileMetadata = FileMetadata.FromFile(filePath, fullHash);
                session.Progress = new TransferProgress(transferId, fileInfo.Name, fileInfo.Length);
                session.Progress.ProgressChanged += p =>
                {
                    ProgressUpdated?.Invoke(p);
                    LogMilestones(transferId, fileInfo.Name, p);
                };
                session.Progress.Start();

                // STREAMING WITH SLIDING WINDOW FLOW CONTROL — no stop-and-wait, cumulative ACKs
                // We use a sliding window to keep the pipeline full without overloading the network/RDP stack.
                await foreach (var (seq, data, dataLen) in
                    chunker.ReadChunksAsync(session.NextSendSequence, cancellationToken))
                {
                    await session.FlowControlSemaphore.WaitAsync(cancellationToken);

                    var chunkPayload = MessageSerializer.BuildFileChunkPayload(seq, data, dataLen);
                    await _channelService.SendMessageAsync(
                        ChannelMessage.Create(MessageType.FileChunk, transferId, chunkPayload),
                        cancellationToken);

                    session.NextSendSequence = seq + 1;
                    session.Progress.AddBytes(dataLen);
                }

                // Send TransferComplete
                session.TransitionTo(TransferState.Verifying);
                var finalizedHash = string.IsNullOrEmpty(fullHash) ? (chunker.FullFileHash ?? "") : fullHash;
                var completePayload = MessageSerializer.BuildTransferCompletePayload(finalizedHash, fileInfo.Length);
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.TransferComplete, transferId, completePayload),
                    cancellationToken);

                await WaitForStateAsync(session, TransferState.Completed,
                    TimeSpan.FromSeconds(60), cancellationToken);

                session.Progress.Stop();
                var result = session.ToResult();
                TransferCompleted?.Invoke(result);

                var avgSpeed = session.Progress.Elapsed.TotalSeconds > 0
                    ? fileInfo.Length / (1024.0 * 1024 * session.Progress.Elapsed.TotalSeconds) : 0;
                _logger.LogTransferComplete(transferId, fileInfo.Name, fileInfo.Length,
                    session.Progress.Elapsed, avgSpeed, finalizedHash);

                Interlocked.Decrement(ref _queuedCount);
                return result;
            }
            catch (OperationCanceledException)
            {
                session.TransitionTo(TransferState.Cancelled);
                _logger.LogTransferFailed(transferId, fileInfo.Name, "Cancelled", session.Progress?.BytesTransferred ?? 0, session.Duration);
                Interlocked.Decrement(ref _queuedCount);
                return session.ToResult("Transfer cancelled.");
            }
            catch (Exception ex)
            {
                session.TransitionTo(TransferState.Failed);
                _logger.LogTransferFailed(transferId, fileInfo.Name, ex.Message, session.Progress?.BytesTransferred ?? 0, session.Duration);
                _logger.LogPipelineError(transferId, "SendFileAsync", ex.Message);
                Interlocked.Decrement(ref _queuedCount);
                return session.ToResult(ex.Message);
            }
            finally
            {
                _activeSessions.TryRemove(transferId, out _);
                try { _transferSemaphore.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// Gets the count of active transfers.
    /// </summary>
    public int ActiveTransferCount => _activeSessions.Count;

    // ─── Message Handlers ─────────────────────────────────────────

    private async Task HandleFileRequestAsync(ChannelMessage message)
    {
        var (direction, fileName, fileSize, destPath) =
            MessageSerializer.ParseFileRequestPayload(message.Payload);

        if (direction == TransferDirection.ServerToClient)
        {
            if (_activeSessions.Count >= ProtocolConstants.MaxConcurrentTransfers)
            {
                var errPayload = MessageSerializer.BuildErrorPayload(
                    TransferErrorCode.ChannelBusy,
                    "Channel is busy with another transfer.");
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload),
                    default);
                return;
            }

            // Incoming file from server
            var session = new TransferSession(message.TransferId, TransferDirection.ServerToClient)
            {
                DestinationPath = string.IsNullOrEmpty(destPath) ? _defaultReceiveDir : destPath,
            };
            _activeSessions[message.TransferId] = session;
            session.TransitionTo(TransferState.Negotiating);

            Console.WriteLine($"\n  ► Incoming file: {fileName} ({fileSize:N0} bytes)");
            Console.WriteLine($"    Destination: {session.DestinationPath}");

            // Send ACK
            await _channelService.SendMessageAsync(
                ChannelMessage.Create(MessageType.FileRequestAck, message.TransferId),
                default);
        }
    }

    private Task HandleFileRequestAckAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
            session.TransitionTo(TransferState.Transferring);
        return Task.CompletedTask;
    }

    private async Task HandleFileHeaderAsync(ChannelMessage message)
    {
        if (!_activeSessions.TryGetValue(message.TransferId, out var session))
            return;

        var (fileName, fileSize, sha256, createdUtc, modifiedUtc, chunkSize) =
            MessageSerializer.ParseFileHeaderPayload(message.Payload);

        session.FileMetadata = new FileMetadata
        {
            FileName = fileName,
            FileSize = fileSize,
            Sha256Hash = sha256,
            CreatedUtc = createdUtc,
            ModifiedUtc = modifiedUtc,
            ChunkSize = chunkSize,
        };

        // Create file assembler
        var destDir = session.DestinationPath;
        if (string.IsNullOrEmpty(destDir)) destDir = _defaultReceiveDir;
        Directory.CreateDirectory(destDir);

        var assembler = new FileAssembler(
            destDir, fileName, fileSize, sha256, chunkSize, message.TransferId);
        assembler.Open();
        _assemblers[message.TransferId] = assembler;

        _loggedMilestones.Clear();
        _logger.LogTransferStart(message.TransferId, fileName, fileSize, "VDI → Host");

        session.Progress = new TransferProgress(message.TransferId, fileName, fileSize);
        session.Progress.ProgressChanged += p =>
        {
            ProgressUpdated?.Invoke(p);
            LogMilestones(message.TransferId, fileName, p);
        };
        session.Progress.Start();
        session.TransitionTo(TransferState.Transferring);

        // Send ACK
        await _channelService.SendMessageAsync(
            ChannelMessage.Create(MessageType.FileHeaderAck, message.TransferId));
    }

    private Task HandleFileHeaderAckAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
            session.HeaderAckSource.TrySetResult(true);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Handles incoming file chunks. Uses sliding window with cumulative ACKs.
    /// </summary>
    private async Task HandleFileChunkAsync(ChannelMessage message)
    {
        if (!_activeSessions.TryGetValue(message.TransferId, out var session))
            return;

        var (seq, data) = MessageSerializer.ParseFileChunkPayload(message.Payload);

        // Write chunk to assembler
        if (_assemblers.TryGetValue(message.TransferId, out var assembler))
        {
            try
            {
                await assembler.WriteChunkAsync(seq, data);
            }
            catch (Exception ex)
            {
                _logger.LogPipelineError(message.TransferId, "WriteChunkAsync", ex.Message);
                
                var errPayload = MessageSerializer.BuildErrorPayload(
                    TransferErrorCode.Unknown, $"Chunk write failed: {ex.Message}");
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload));
                return;
            }
        }

        session.Progress?.AddBytes(data.Length);
        session.NextExpectedSequence = seq + 1;

        // Send cumulative ACK every AckInterval chunks, or on the last chunk
        if (session.FileMetadata != null)
        {
            long totalChunks = (session.FileMetadata.FileSize + session.FileMetadata.ChunkSize - 1) / session.FileMetadata.ChunkSize;
            bool shouldAck = ((seq + 1) % ProtocolConstants.AckInterval == 0) || (seq == totalChunks - 1);
            if (shouldAck)
            {
                var ackPayload = MessageSerializer.BuildChunkAckPayload(seq, true);
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.ChunkAck, message.TransferId, ackPayload));
            }
        }
    }

    private Task HandleChunkAckAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
            var (seq, success) = MessageSerializer.ParseChunkAckPayload(message.Payload);
            if (success)
            {
                lock (session)
                {
                    if (seq > session.LastAcknowledgedSequence)
                    {
                        var acknowledgedCount = (int)(seq - session.LastAcknowledgedSequence);
                        session.LastAcknowledgedSequence = seq;
                        try
                        {
                            session.FlowControlSemaphore.Release(acknowledgedCount);
                        }
                        catch (ObjectDisposedException) { }
                        catch (SemaphoreFullException) { }
                    }
                }
            }
        }
        return Task.CompletedTask;
    }

    private async Task HandleTransferCompleteAsync(ChannelMessage message)
    {
        if (!_activeSessions.TryGetValue(message.TransferId, out var session))
            return;

        session.TransitionTo(TransferState.Verifying);

        if (_assemblers.TryRemove(message.TransferId, out var assembler))
        {
            try
            {
                var (expectedHash, _) = MessageSerializer.ParseTransferCompletePayload(message.Payload);
                var verified = await assembler.FinalizeAsync(expectedHash, session.CancellationTokenSource.Token);
                if (verified)
                {
                    session.TransitionTo(TransferState.Completed);
                    session.Progress?.Stop();

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"\n  ✓ File received: {session.FileMetadata?.FileName}");
                    Console.ResetColor();

                    // Send ACK
                    await _channelService.SendMessageAsync(
                        ChannelMessage.Create(MessageType.TransferCompleteAck, message.TransferId));

                    var result = session.ToResult();
                    TransferCompleted?.Invoke(result);

                    var elapsed = session.Progress?.Elapsed ?? session.Duration;
                    var avgSpeed = elapsed.TotalSeconds > 0
                        ? (session.FileMetadata?.FileSize ?? 0) / (1024.0 * 1024 * elapsed.TotalSeconds) : 0;
                    _logger.LogTransferComplete(message.TransferId, session.FileMetadata?.FileName ?? "",
                        session.FileMetadata?.FileSize ?? 0, elapsed, avgSpeed, expectedHash);
                }
                else
                {
                    session.TransitionTo(TransferState.Failed);
                    _logger.LogTransferFailed(message.TransferId, session.FileMetadata?.FileName ?? "", "File verification failed", session.Progress?.BytesTransferred ?? 0, session.Duration);
                    var errPayload = MessageSerializer.BuildErrorPayload(
                        TransferErrorCode.HashMismatch, "File verification failed.");
                    await _channelService.SendMessageAsync(
                        ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload));
                }
            }
            catch (Exception ex)
            {
                session.TransitionTo(TransferState.Failed);
                _logger.LogTransferFailed(message.TransferId, session.FileMetadata?.FileName ?? "", ex.Message, session.Progress?.BytesTransferred ?? 0, session.Duration);
                Console.Error.WriteLine($"  [ERROR] Finalization failed: {ex.Message}");
                
                var errPayload = MessageSerializer.BuildErrorPayload(
                    TransferErrorCode.Unknown, $"Finalization failed: {ex.Message}");
                try
                {
                    await _channelService.SendMessageAsync(
                        ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload));
                }
                catch { }

                assembler.Cleanup();
            }
            finally
            {
                assembler.Dispose();
            }
        }

        _activeSessions.TryRemove(message.TransferId, out _);
    }

    private Task HandleTransferCompleteAckAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
            session.TransitionTo(TransferState.Completed);
        return Task.CompletedTask;
    }

    private Task HandleCancelTransferAsync(ChannelMessage message)
    {
        if (_activeSessions.TryRemove(message.TransferId, out var session))
        {
            session.TransitionTo(TransferState.Cancelled);
            session.CancellationTokenSource.Cancel();
            _logger.LogTransferFailed(message.TransferId, session.FileMetadata?.FileName ?? "unknown", "Cancelled by remote", session.Progress?.BytesTransferred ?? 0, session.Duration);
        }
        if (_assemblers.TryRemove(message.TransferId, out var assembler))
        {
            assembler.Cleanup();
            assembler.Dispose();
        }
        return Task.CompletedTask;
    }

    private Task HandleErrorAsync(ChannelMessage message)
    {
        var (errorCode, errorMessage) = MessageSerializer.ParseErrorPayload(message.Payload);
        Console.Error.WriteLine($"  [ERROR] {errorCode}: {errorMessage}");

        if (_activeSessions.TryRemove(message.TransferId, out var session))
        {
            session.LastErrorCode = errorCode;
            session.TransitionTo(TransferState.Failed);
            _logger.LogPipelineError(message.TransferId, $"Error:{errorCode}", errorMessage);
            TransferCompleted?.Invoke(
                TransferResult.Failed(message.TransferId, errorCode, errorMessage));
        }
        if (_assemblers.TryRemove(message.TransferId, out var assembler))
        {
            assembler.Cleanup();
            assembler.Dispose();
        }
        return Task.CompletedTask;
    }

    // ─── Helpers ──────────────────────────────────────────────────

    private void LogMilestones(Guid transferId, string fileName, TransferProgress p)
    {
        var pct = (int)p.Percentage;
        foreach (var milestone in new[] { 25, 50, 75 })
        {
            if (pct >= milestone && _loggedMilestones.Add(milestone))
            {
                var speedMBps = p.SpeedBytesPerSecond / (1024.0 * 1024);
                _logger.LogMilestone(transferId, fileName, milestone, speedMBps, p.Elapsed);
            }
        }
    }

    private static async Task WaitForStateAsync(
        TransferSession session, TransferState targetState,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (session.State != targetState && session.IsActive)
        {
            if (sw.Elapsed > timeout)
            {
                session.TransitionTo(TransferState.Failed);
                return;
            }
            await Task.Delay(50, cancellationToken);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var session in _activeSessions.Values)
        {
            session.CancellationTokenSource.Cancel();
            session.Dispose();
        }
        foreach (var assembler in _assemblers.Values)
        {
            assembler.Cleanup();
            assembler.Dispose();
        }
        _logger.Dispose();
    }
}
