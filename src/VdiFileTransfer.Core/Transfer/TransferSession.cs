namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// States of a file transfer session.
/// </summary>
public enum TransferState
{
    /// <summary>No transfer in progress.</summary>
    Idle,
    /// <summary>Negotiating transfer parameters.</summary>
    Negotiating,
    /// <summary>Actively transferring data chunks.</summary>
    Transferring,
    /// <summary>All chunks sent/received; verifying integrity.</summary>
    Verifying,
    /// <summary>Transfer completed successfully.</summary>
    Completed,
    /// <summary>Transfer failed.</summary>
    Failed,
    /// <summary>Transfer was cancelled.</summary>
    Cancelled,
    /// <summary>Waiting to resume after disconnection.</summary>
    WaitingForResume,
}

/// <summary>
/// Manages the state machine for a single file transfer.
/// Tracks sequence numbers, acknowledgments, and handles flow control.
/// 
/// Thread-safe: uses locks for state transitions.
/// </summary>
public sealed class TransferSession
{
    private readonly object _lock = new();
    private TransferState _state = TransferState.Idle;

    /// <summary>
    /// Unique transfer identifier. Used for multiplexing.
    /// </summary>
    public Guid TransferId { get; }

    /// <summary>
    /// Direction of this transfer.
    /// </summary>
    public Protocol.TransferDirection Direction { get; }

    /// <summary>
    /// Current state of the transfer.
    /// </summary>
    public TransferState State
    {
        get { lock (_lock) { return _state; } }
        private set { lock (_lock) { _state = value; } }
    }

    /// <summary>
    /// Metadata of the file being transferred.
    /// Set after the FileHeader is exchanged.
    /// </summary>
    public Models.FileMetadata? FileMetadata { get; set; }

    /// <summary>
    /// Progress tracker for this transfer.
    /// </summary>
    public TransferProgress? Progress { get; set; }

    /// <summary>
    /// Destination path specified by the user.
    /// </summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>
    /// Source file path (for sends).
    /// </summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// The sequence number of the next chunk to send.
    /// </summary>
    public long NextSendSequence { get; set; }

    /// <summary>
    /// The last sequence number that was acknowledged by the receiver.
    /// </summary>
    public long LastAcknowledgedSequence { get; set; } = -1;

    /// <summary>
    /// The sequence number of the next chunk expected by the receiver.
    /// </summary>
    public long NextExpectedSequence { get; set; }

    /// <summary>
    /// Number of retry attempts for the current chunk.
    /// </summary>
    public int RetryCount { get; set; }

    /// <summary>
    /// The last error code received from the remote side.
    /// </summary>
    public Protocol.TransferErrorCode LastErrorCode { get; set; } = Protocol.TransferErrorCode.None;

    /// <summary>
    /// When the transfer started.
    /// </summary>
    public DateTime StartedUtc { get; private set; }

    /// <summary>
    /// When the transfer completed or failed.
    /// </summary>
    public DateTime? CompletedUtc { get; private set; }

    /// <summary>
    /// Cancellation token source for this transfer.
    /// </summary>
    public CancellationTokenSource CancellationTokenSource { get; } = new();

    /// <summary>
    /// Semaphore for flow control — limits in-flight chunks.
    /// </summary>
    public SemaphoreSlim FlowControlSemaphore { get; } =
        new(Protocol.ProtocolConstants.SlidingWindowSize,
            Protocol.ProtocolConstants.SlidingWindowSize);

    /// <summary>
    /// Resume manifest for this transfer (if resumable).
    /// </summary>
    public ResumeManifest? ResumeManifest { get; set; }

    /// <summary>
    /// Completed when the file header is acknowledged by the receiver.
    /// </summary>
    public TaskCompletionSource<bool> HeaderAckSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Event raised when state changes.
    /// </summary>
    public event Action<TransferSession, TransferState>? StateChanged;

    public TransferSession(Guid transferId, Protocol.TransferDirection direction)
    {
        TransferId = transferId;
        Direction = direction;
    }

    /// <summary>
    /// Transitions to a new state.
    /// </summary>
    public void TransitionTo(TransferState newState)
    {
        lock (_lock)
        {
            var oldState = _state;
            _state = newState;

            if (newState == TransferState.Transferring && StartedUtc == default)
                StartedUtc = DateTime.UtcNow;

            if (newState is TransferState.Completed or TransferState.Failed or TransferState.Cancelled)
                CompletedUtc = DateTime.UtcNow;

            StateChanged?.Invoke(this, newState);
        }
    }

    /// <summary>
    /// Whether this transfer is still active (not completed/failed/cancelled).
    /// </summary>
    public bool IsActive => State is TransferState.Negotiating
        or TransferState.Transferring
        or TransferState.Verifying
        or TransferState.WaitingForResume;

    /// <summary>
    /// Duration of the transfer so far.
    /// </summary>
    public TimeSpan Duration
    {
        get
        {
            if (StartedUtc == default) return TimeSpan.Zero;
            var end = CompletedUtc ?? DateTime.UtcNow;
            return end - StartedUtc;
        }
    }

    /// <summary>
    /// Number of unacknowledged in-flight chunks.
    /// </summary>
    public long InFlightChunks => NextSendSequence - LastAcknowledgedSequence - 1;

    /// <summary>
    /// Creates a transfer result based on the current state.
    /// </summary>
    public Models.TransferResult ToResult(string? errorMessage = null)
    {
        if (State == TransferState.Completed)
        {
            return Models.TransferResult.Succeeded(
                TransferId,
                Progress?.BytesTransferred ?? 0,
                Duration,
                SourcePath,
                DestinationPath);
        }

        return Models.TransferResult.Failed(
            TransferId,
            Protocol.TransferErrorCode.Unknown,
            errorMessage ?? "Transfer did not complete successfully.",
            Progress?.BytesTransferred ?? 0,
            Duration);
    }

    /// <summary>
    /// Disposes resources.
    /// </summary>
    public void Dispose()
    {
        CancellationTokenSource.Dispose();
        FlowControlSemaphore.Dispose();
    }
}
