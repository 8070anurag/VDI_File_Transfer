namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// Tracks the progress of an active file transfer.
/// Uses high-resolution Stopwatch and exponential moving average for smooth speed/ETA.
/// </summary>
public sealed class TransferProgress
{
    private readonly object _lock = new();
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();
    private readonly System.Diagnostics.Stopwatch _speedSampler = new();
    private long _bytesTransferred;
    private long _lastSpeedSampleBytes;
    private double _emaSpeed; // Exponential moving average speed (bytes/sec)
    private bool _hasFirstSample;

    /// <summary>
    /// EMA smoothing factor. 0.3 = 30% weight on new sample, 70% on history.
    /// Provides stable readings while still being responsive to speed changes.
    /// </summary>
    private const double EmaSmoothingFactor = 0.3;

    /// <summary>
    /// Minimum sampling interval in seconds for speed calculation.
    /// </summary>
    private const double MinSampleIntervalSec = 1.0;

    /// <summary>
    /// Unique transfer identifier.
    /// </summary>
    public Guid TransferId { get; }

    /// <summary>
    /// Name of the file being transferred.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Total file size in bytes.
    /// </summary>
    public long TotalBytes { get; }

    /// <summary>
    /// Number of bytes transferred so far.
    /// </summary>
    public long BytesTransferred
    {
        get { lock (_lock) { return _bytesTransferred; } }
    }

    /// <summary>
    /// Transfer completion percentage (0.0 – 100.0).
    /// </summary>
    public double Percentage =>
        TotalBytes > 0 ? (double)BytesTransferred / TotalBytes * 100.0 : 0;

    /// <summary>
    /// Current transfer speed in bytes per second (exponential moving average).
    /// </summary>
    public double SpeedBytesPerSecond { get; private set; }

    /// <summary>
    /// Estimated time remaining.
    /// </summary>
    public TimeSpan EstimatedTimeRemaining
    {
        get
        {
            if (SpeedBytesPerSecond <= 0) return TimeSpan.MaxValue;
            var remaining = TotalBytes - BytesTransferred;
            return TimeSpan.FromSeconds(remaining / SpeedBytesPerSecond);
        }
    }

    /// <summary>
    /// Total elapsed time since the transfer started.
    /// </summary>
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>
    /// Fired when progress is updated (after each chunk).
    /// </summary>
    public event Action<TransferProgress>? ProgressChanged;

    public TransferProgress(Guid transferId, string fileName, long totalBytes)
    {
        TransferId = transferId;
        FileName = fileName;
        TotalBytes = totalBytes;
    }

    /// <summary>
    /// Starts tracking elapsed time.
    /// </summary>
    public void Start()
    {
        _stopwatch.Start();
        _speedSampler.Start();
    }

    /// <summary>
    /// Records that additional bytes have been transferred.
    /// Updates speed calculation and raises the ProgressChanged event.
    /// </summary>
    /// <param name="bytes">Number of additional bytes transferred.</param>
    public void AddBytes(long bytes)
    {
        lock (_lock)
        {
            _bytesTransferred += bytes;
        }

        // Update speed using high-resolution Stopwatch every 1 second
        var elapsedSec = _speedSampler.Elapsed.TotalSeconds;
        if (elapsedSec >= MinSampleIntervalSec)
        {
            var currentBytes = BytesTransferred;
            var bytesSinceSample = currentBytes - _lastSpeedSampleBytes;
            var instantSpeed = bytesSinceSample / elapsedSec;

            if (!_hasFirstSample)
            {
                _emaSpeed = instantSpeed;
                _hasFirstSample = true;
            }
            else
            {
                // Exponential moving average: smooth out jitter
                _emaSpeed = (EmaSmoothingFactor * instantSpeed) + ((1.0 - EmaSmoothingFactor) * _emaSpeed);
            }

            SpeedBytesPerSecond = _emaSpeed;
            _lastSpeedSampleBytes = currentBytes;
            _speedSampler.Restart();
        }

        ProgressChanged?.Invoke(this);
    }

    /// <summary>
    /// Sets the transferred bytes to a specific value (used for resume).
    /// </summary>
    public void SetBytesTransferred(long bytes)
    {
        lock (_lock)
        {
            _bytesTransferred = bytes;
            _lastSpeedSampleBytes = bytes;
        }
    }

    /// <summary>
    /// Stops the elapsed timer.
    /// </summary>
    public void Stop()
    {
        _stopwatch.Stop();
        _speedSampler.Stop();
    }

    /// <summary>
    /// Human-readable speed string.
    /// </summary>
    public string FormattedSpeed => FormatSpeed(SpeedBytesPerSecond);

    /// <summary>
    /// Human-readable transferred / total string.
    /// </summary>
    public string FormattedTransferred =>
        $"{FormatSize(BytesTransferred)} / {FormatSize(TotalBytes)}";

    /// <summary>
    /// Human-readable ETA string.
    /// </summary>
    public string FormattedEta
    {
        get
        {
            var eta = EstimatedTimeRemaining;
            if (eta == TimeSpan.MaxValue) return "calculating...";
            if (eta.TotalHours >= 1) return $"{eta.Hours}h {eta.Minutes}m {eta.Seconds}s";
            if (eta.TotalMinutes >= 1) return $"{eta.Minutes}m {eta.Seconds}s";
            return $"{eta.Seconds}s";
        }
    }

    /// <summary>
    /// Renders a console progress bar string.
    /// </summary>
    /// <param name="width">Width of the progress bar in characters.</param>
    public string RenderProgressBar(int width = 20)
    {
        var filled = (int)(Percentage / 100.0 * width);
        var empty = width - filled;
        var bar = new string('█', filled) + new string('░', empty);
        return $"  [{bar}] {Percentage:0.0}% | {FormattedTransferred} | {FormattedSpeed} | ETA: {FormattedEta}";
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
}
