using System.Collections.Concurrent;
using VdiFileTransfer.Core.Models;
using VdiFileTransfer.Core.Protocol;
using VdiFileTransfer.Core.Transfer;

namespace VdiFileTransfer.Server.Services;

/// <summary>
/// Orchestrates file send and receive operations over the virtual channel.
/// Handles the complete protocol flow:
///   FileRequest → FileHeader → FileChunks (streamed, no per-chunk ACK) → TransferComplete
/// 
/// Uses fire-and-forget streaming: chunks are sent without waiting for acknowledgment.
/// The DVC transport provides reliable ordered delivery. Integrity is verified at the end
/// via full-file SHA-256 hash.
/// </summary>
internal sealed class FileTransferService : IDisposable
{
    private readonly ChannelService _channelService;
    private readonly ConcurrentDictionary<Guid, TransferSession> _activeSessions = new();
    private readonly ConcurrentDictionary<Guid, FileAssembler> _assemblers = new();
    private readonly SemaphoreSlim _transferSemaphore = new(1, 1);
    private readonly TransferLogger _logger;
    private readonly HashSet<int> _loggedMilestones = new();
    private int _queuedCount;
    private string _defaultReceiveDir = string.Empty;
    private bool _disposed;

    /// <summary>
    /// Fired when a transfer completes (success or failure).
    /// </summary>
    public event Action<TransferResult>? TransferCompleted;

    /// <summary>
    /// Fired when progress is updated.
    /// </summary>
    public event Action<TransferProgress>? ProgressUpdated;

    /// <summary>
    /// Fired when an incoming file transfer request is received from the client.
    /// </summary>
    public event Func<string, long, string, Task<bool>>? IncomingTransferRequested;

    public FileTransferService(ChannelService channelService)
    {
        _channelService = channelService;
        _logger = TransferLogger.CreateDefault();

        // Register handlers for incoming messages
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
        _channelService.RegisterHandler(MessageType.ResumeRequest, HandleResumeRequestAsync);
        _channelService.RegisterHandler(MessageType.ResumeResponse, HandleResumeResponseAsync);
    }

    /// <summary>
    /// Sends a file from the VDI to the host client.
    /// Uses fire-and-forget streaming — chunks are sent as fast as the DVC transport allows,
    /// without waiting for per-chunk acknowledgments.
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
                $"File exceeds maximum size of {ProtocolConstants.MaxFileSize / (1024 * 1024 * 1024)} GB");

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
                return TransferResult.Failed(Guid.Empty, TransferErrorCode.TransferCancelled, "Transfer was cancelled.");
            }

            var transferId = Guid.NewGuid();
            var session = new TransferSession(transferId, TransferDirection.ServerToClient)
            {
                SourcePath = filePath,
                DestinationPath = destinationPath,
            };

            _activeSessions[transferId] = session;
            _loggedMilestones.Clear();

            try
            {
                session.TransitionTo(TransferState.Negotiating);
                _logger.LogTransferStart(transferId, fileInfo.Name, fileInfo.Length, "VDI → Host");

                // Step 1: Send FileRequest
                var requestPayload = MessageSerializer.BuildFileRequestPayload(
                    TransferDirection.ServerToClient, fileInfo.Name, fileInfo.Length, destinationPath);
                var requestMsg = ChannelMessage.Create(MessageType.FileRequest, transferId, requestPayload);
                await _channelService.SendMessageAsync(requestMsg, cancellationToken);

                // Wait for FileRequestAck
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
                    return session.ToResult("File request was rejected.");
                }

                // Step 2: Chunk and send file data
                using var chunker = new FileChunker(filePath);
                string fullHash = string.Empty;
                if (session.NextSendSequence > 0)
                {
                    fullHash = await chunker.ComputeFullFileHashAsync(cancellationToken);
                }

                // Send FileHeader
                var headerPayload = MessageSerializer.BuildFileHeaderPayload(
                    fileInfo.Name, fileInfo.Length, fullHash,
                    fileInfo.CreationTimeUtc, fileInfo.LastWriteTimeUtc,
                    ProtocolConstants.DefaultChunkSize);
                var headerMsg = ChannelMessage.Create(MessageType.FileHeader, transferId, headerPayload);
                await _channelService.SendMessageAsync(headerMsg, cancellationToken);

                // Wait for the client to acknowledge the file header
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
                        {
                            throw new TimeoutException("Timed out waiting for client to acknowledge the file header.");
                        }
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

                // Step 3: STREAMING WITH SLIDING WINDOW FLOW CONTROL — no stop-and-wait, cumulative ACKs
                // We use a sliding window to keep the pipeline full without overloading the network/RDP stack.
                await foreach (var (seq, data, dataLen) in
                    chunker.ReadChunksAsync(session.NextSendSequence, cancellationToken))
                {
                    await session.FlowControlSemaphore.WaitAsync(cancellationToken);

                    var chunkPayload = MessageSerializer.BuildFileChunkPayload(seq, data, dataLen);
                    var chunkMsg = ChannelMessage.Create(MessageType.FileChunk, transferId, chunkPayload);
                    await _channelService.SendMessageAsync(chunkMsg, cancellationToken);

                    session.NextSendSequence = seq + 1;
                    session.Progress.AddBytes(dataLen);
                }

                // Step 4: Send TransferComplete
                session.TransitionTo(TransferState.Verifying);
                var finalizedHash = string.IsNullOrEmpty(fullHash) ? (chunker.FullFileHash ?? "") : fullHash;
                var completePayload = MessageSerializer.BuildTransferCompletePayload(finalizedHash, fileInfo.Length);
                var completeMsg = ChannelMessage.Create(MessageType.TransferComplete, transferId, completePayload);
                await _channelService.SendMessageAsync(completeMsg, cancellationToken);

                // Wait for TransferCompleteAck
                await WaitForStateAsync(session, TransferState.Completed,
                    TimeSpan.FromSeconds(120), cancellationToken);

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
                return session.ToResult("Transfer was cancelled.");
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
    /// Starts listening for incoming file transfers from the client.
    /// </summary>
    public async Task ListenForTransfersAsync(
        string defaultDestinationDir, CancellationToken cancellationToken = default)
    {
        _defaultReceiveDir = defaultDestinationDir;
        Console.WriteLine($"  Listening for incoming file transfers...");
        Console.WriteLine($"  Default save directory: {defaultDestinationDir}");
        Console.WriteLine($"  Press Ctrl+C to stop.");
        Console.WriteLine();

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Gets the number of active transfers.
    /// </summary>
    public int ActiveTransferCount => _activeSessions.Count;

    /// <summary>
    /// Gets all active transfer sessions.
    /// </summary>
    public IEnumerable<TransferSession> ActiveSessions => _activeSessions.Values;

    // ─── Message Handlers ─────────────────────────────────────────

    private async Task HandleFileRequestAsync(ChannelMessage message)
    {
        var (direction, fileName, fileSize, destPath) =
            MessageSerializer.ParseFileRequestPayload(message.Payload);

        if (direction == TransferDirection.ClientToServer)
        {
            if (_activeSessions.Count >= ProtocolConstants.MaxConcurrentTransfers)
            {
                var errPayload = MessageSerializer.BuildErrorPayload(
                    TransferErrorCode.ChannelBusy,
                    "Channel is busy with another transfer.");
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload));
                return;
            }

            var accepted = true;
            if (IncomingTransferRequested != null)
            {
                accepted = await IncomingTransferRequested(fileName, fileSize, destPath);
            }

            if (accepted)
            {
                var session = new TransferSession(message.TransferId, TransferDirection.ClientToServer)
                {
                    DestinationPath = destPath,
                };
                _activeSessions[message.TransferId] = session;
                session.TransitionTo(TransferState.Negotiating);

                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.FileRequestAck, message.TransferId));
            }
            else
            {
                var errPayload = MessageSerializer.BuildErrorPayload(
                    TransferErrorCode.AccessDenied, "Transfer rejected by user.");
                await _channelService.SendMessageAsync(
                    ChannelMessage.Create(MessageType.Error, message.TransferId, errPayload));
            }
        }
    }

    private Task HandleFileRequestAckAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
            session.TransitionTo(TransferState.Transferring);
        }
        return Task.CompletedTask;
    }

    private async Task HandleFileHeaderAsync(ChannelMessage message)
    {
        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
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

            var destDir = session.DestinationPath;
            if (string.IsNullOrEmpty(destDir)) destDir = _defaultReceiveDir;
            if (string.IsNullOrEmpty(destDir)) destDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "VdiTransfers");
            Directory.CreateDirectory(destDir);

            var assembler = new FileAssembler(
                destDir, fileName, fileSize, sha256, chunkSize, message.TransferId);
            assembler.Open();
            _assemblers[message.TransferId] = assembler;

            _loggedMilestones.Clear();
            _logger.LogTransferStart(message.TransferId, fileName, fileSize, "Host → VDI");

            session.Progress = new TransferProgress(message.TransferId, fileName, fileSize);
            session.Progress.ProgressChanged += p =>
            {
                ProgressUpdated?.Invoke(p);
                LogMilestones(message.TransferId, fileName, p);
            };
            session.Progress.Start();
            session.TransitionTo(TransferState.Transferring);

            await _channelService.SendMessageAsync(
                ChannelMessage.Create(MessageType.FileHeaderAck, message.TransferId));
        }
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
                    session.Progress?.Stop();
                    session.TransitionTo(TransferState.Completed);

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
        {
            session.TransitionTo(TransferState.Completed);
        }
        return Task.CompletedTask;
    }

    private Task HandleCancelTransferAsync(ChannelMessage message)
    {
        if (_activeSessions.TryRemove(message.TransferId, out var session))
        {
            session.TransitionTo(TransferState.Cancelled);
            session.CancellationTokenSource.Cancel();
            _logger.LogTransferFailed(message.TransferId, session.FileMetadata?.FileName ?? "unknown", "Cancelled by remote", session.Progress?.BytesTransferred ?? 0, session.Duration);
            var result = session.ToResult("Transfer cancelled by remote side.");
            TransferCompleted?.Invoke(result);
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

        if (_activeSessions.TryRemove(message.TransferId, out var session))
        {
            session.LastErrorCode = errorCode;
            session.TransitionTo(TransferState.Failed);
            _logger.LogPipelineError(message.TransferId, $"Error:{errorCode}", errorMessage);
            var result = TransferResult.Failed(message.TransferId, errorCode, errorMessage);
            TransferCompleted?.Invoke(result);
        }
        if (_assemblers.TryRemove(message.TransferId, out var assembler))
        {
            assembler.Cleanup();
            assembler.Dispose();
        }

        Console.WriteLine($"  [ERROR] {errorCode}: {errorMessage}");
        return Task.CompletedTask;
    }

    private Task HandleResumeRequestAsync(ChannelMessage message)
    {
        var (lastSeq, partialHash) = MessageSerializer.ParseResumeRequestPayload(message.Payload);

        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
            var responsePayload = MessageSerializer.BuildResumeResponsePayload(true, lastSeq + 1);
            return _channelService.SendMessageAsync(
                ChannelMessage.Create(MessageType.ResumeResponse, message.TransferId, responsePayload));
        }

        var rejectPayload = MessageSerializer.BuildResumeResponsePayload(false, 0);
        return _channelService.SendMessageAsync(
            ChannelMessage.Create(MessageType.ResumeResponse, message.TransferId, rejectPayload));
    }

    private Task HandleResumeResponseAsync(ChannelMessage message)
    {
        var (accepted, resumeFromSeq) = MessageSerializer.ParseResumeResponsePayload(message.Payload);

        if (_activeSessions.TryGetValue(message.TransferId, out var session))
        {
            if (accepted)
            {
                session.NextSendSequence = resumeFromSeq;
                session.TransitionTo(TransferState.Transferring);
            }
            else
            {
                session.TransitionTo(TransferState.Failed);
            }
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
        _activeSessions.Clear();

        foreach (var assembler in _assemblers.Values)
        {
            assembler.Cleanup();
            assembler.Dispose();
        }
        _assemblers.Clear();

        _logger.Dispose();
    }
}
