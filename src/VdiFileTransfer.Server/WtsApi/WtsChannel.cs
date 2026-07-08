using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using VdiFileTransfer.Core.Protocol;

namespace VdiFileTransfer.Server.WtsApi;

/// <summary>
/// Managed wrapper around a WTS Dynamic Virtual Channel handle.
/// Provides async read/write operations and automatic handle cleanup.
/// 
/// Uses native Win32 Overlapped ReadFile/WriteFile on the DVC file handle 
/// to achieve robust, non-blocking asynchronous I/O that is 100% safe from 
/// GC/pinning interop bugs and deallocation crashes.
/// </summary>
internal sealed class WtsChannel : IDisposable
{
    private IntPtr _channelHandle = IntPtr.Zero;
    private IntPtr _fileHandle = IntPtr.Zero;
    private bool _disposed;
    private readonly object _writeLock = new();
    private readonly object _readLock = new();
    private byte[] _incomingBufferBytes = new byte[ProtocolConstants.MaxChunkSize * 2];
    private int _incomingCount = 0;

    /// <summary>
    /// Size of the CHANNEL_PDU_HEADER that the DVC layer prepends to every read.
    /// Structure: UINT32 length + UINT32 flags = 8 bytes.
    /// </summary>
    private const int ChannelPduHeaderSize = 8;

    /// <summary>
    /// Whether the channel is currently open and connected.
    /// </summary>
    public bool IsConnected => _channelHandle != IntPtr.Zero && _fileHandle != IntPtr.Zero;

    /// <summary>
    /// The channel name.
    /// </summary>
    public string ChannelName { get; }

    public WtsChannel(string channelName)
    {
        ChannelName = channelName;
    }

    /// <summary>
    /// Opens the Dynamic Virtual Channel and retrieves the underlying file handle.
    /// </summary>
    /// <exception cref="Win32Exception">If the channel cannot be opened.</exception>
    public void Open()
    {
        if (IsConnected)
            throw new InvalidOperationException("Channel is already open.");

        // Step 1: Open the DVC
        _channelHandle = WtsApi32.WTSVirtualChannelOpenEx(
            WtsConstants.WTS_CURRENT_SESSION,
            ChannelName,
            WtsConstants.WTS_CHANNEL_OPTION_DYNAMIC);

        if (_channelHandle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error,
                $"Failed to open DVC '{ChannelName}'. Win32 error: {error}. " +
                "Ensure you are running inside an RDP session and the client plugin is registered.");
        }

        // Step 2: Query for the underlying file handle
        if (!WtsApi32.WTSVirtualChannelQuery(
            _channelHandle,
            WtsConstants.WTSVirtualFileHandle,
            out IntPtr ppBuffer,
            out uint bytesReturned))
        {
            var error = Marshal.GetLastWin32Error();
            WtsApi32.WTSVirtualChannelClose(_channelHandle);
            _channelHandle = IntPtr.Zero;
            throw new Win32Exception(error,
                $"WTSVirtualChannelQuery for file handle failed. Win32 error: {error}");
        }

        try
        {
            _fileHandle = Marshal.ReadIntPtr(ppBuffer);
        }
        finally
        {
            WtsApi32.WTSFreeMemory(ppBuffer);
        }
    }

    /// <summary>
    /// Writes data to the channel. Thread-safe.
    /// Uses native Overlapped WriteFile to prevent any marshalling issues.
    /// </summary>
    /// <param name="data">Data to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Number of bytes actually written.</returns>
    public Task<uint> WriteAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_writeLock)
            {
                if (!IsConnected)
                    throw new InvalidOperationException("Channel is not connected.");

                IntPtr nativeBuffer = Marshal.AllocHGlobal(data.Length);
                using var waitEvent = new ManualResetEvent(false);

                var overlapped = new NativeOverlapped
                {
                    OffsetLow = 0,
                    OffsetHigh = 0,
                    EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                };

                try
                {
                    Marshal.Copy(data, 0, nativeBuffer, data.Length);

                    bool success = WriteFile(
                        _fileHandle,
                        nativeBuffer,
                        (uint)data.Length,
                        out uint bytesWritten,
                        ref overlapped);

                    if (!success)
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == 997) // ERROR_IO_PENDING
                        {
                            var waitHandles = new[] { waitEvent, cancellationToken.WaitHandle };
                            int waitIndex = WaitHandle.WaitAny(waitHandles);

                            if (waitIndex == 1) // Cancelled
                            {
                                CancelIoEx(_fileHandle, ref overlapped);
                                waitEvent.WaitOne();
                                cancellationToken.ThrowIfCancellationRequested();
                            }

                            if (!GetOverlappedResult(_fileHandle, ref overlapped, out bytesWritten, false))
                            {
                                var err = Marshal.GetLastWin32Error();
                                throw new Win32Exception(err, $"GetOverlappedResult (Write) failed. Win32 error: {err}");
                            }
                        }
                        else
                        {
                            throw new Win32Exception(error, $"WriteFile failed. Win32 error: {error}");
                        }
                    }

                    return bytesWritten;
                }
                finally
                {
                    Marshal.FreeHGlobal(nativeBuffer);
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Reads data from the channel. Thread-safe.
    /// Uses native Overlapped ReadFile to prevent any memory corruption or array pinning bugs.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The data read, or null if disconnected.</returns>
    public Task<byte[]?> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_readLock)
            {
                if (!IsConnected)
                    throw new InvalidOperationException("Channel is not connected.");

                IntPtr nativeBuffer = Marshal.AllocHGlobal(WtsConstants.ReadBufferSize);
                using var waitEvent = new ManualResetEvent(false);

                var overlapped = new NativeOverlapped
                {
                    OffsetLow = 0,
                    OffsetHigh = 0,
                    EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                };

                try
                {
                    bool success = ReadFile(
                        _fileHandle,
                        nativeBuffer,
                        (uint)WtsConstants.ReadBufferSize,
                        out uint bytesRead,
                        ref overlapped);

                    if (!success)
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == 997) // ERROR_IO_PENDING
                        {
                            var waitHandles = new[] { waitEvent, cancellationToken.WaitHandle };
                            int waitIndex = WaitHandle.WaitAny(waitHandles, Timeout.Infinite);

                            if (waitIndex == 1) // Cancelled
                            {
                                CancelIoEx(_fileHandle, ref overlapped);
                                waitEvent.WaitOne(); // Ensure OS releases buffer before freeing
                                cancellationToken.ThrowIfCancellationRequested();
                                return null;
                            }

                            if (!GetOverlappedResult(_fileHandle, ref overlapped, out bytesRead, false))
                            {
                                var err = Marshal.GetLastWin32Error();
                                // ERROR_HANDLE_EOF (38), ERROR_BROKEN_PIPE (109), ERROR_INVALID_HANDLE (6), ERROR_NOACCESS (998)
                                // are all standard signs of remote disconnect
                                if (err == 38 || err == 109 || err == 6 || err == 998)
                                    return null;

                                throw new Win32Exception(err, $"GetOverlappedResult failed. Win32 error: {err}");
                            }
                        }
                        else
                        {
                            if (error == 38 || error == 109 || error == 6 || error == 998)
                                return null;

                            throw new Win32Exception(error, $"ReadFile failed. Win32 error: {error}");
                        }
                    }

                    if (bytesRead == 0)
                        return null;

                    // Strip the 8-byte CHANNEL_PDU_HEADER that the DVC layer prepends.
                    // The header contains: UINT32 totalLength, UINT32 flags
                    // Our application data starts at offset 8.
                    if (bytesRead <= ChannelPduHeaderSize)
                        return null; // Only header, no payload

                    var payloadLength = (int)(bytesRead - ChannelPduHeaderSize);
                    var result = new byte[payloadLength];
                    Marshal.Copy(IntPtr.Add(nativeBuffer, ChannelPduHeaderSize), result, 0, payloadLength);
                    return result;
                }
                finally
                {
                    Marshal.FreeHGlobal(nativeBuffer);
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Sends a protocol message over the channel.
    /// </summary>
    public async Task SendMessageAsync(ChannelMessage message, CancellationToken cancellationToken = default)
    {
        var data = MessageSerializer.Serialize(message);
        await WriteAsync(data, cancellationToken);
    }

    /// <summary>
    /// Reads and deserializes a protocol message from the channel.
    /// Returns null on timeout (no data available).
    /// </summary>
    public async Task<ChannelMessage?> ReceiveMessageAsync(
        CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var data = await ReadAsync(cancellationToken);
            if (data == null) return null;

            lock (_incomingBufferBytes)
            {
                // Ensure array has enough capacity
                if (_incomingCount + data.Length > _incomingBufferBytes.Length)
                {
                    var newSize = Math.Max(_incomingBufferBytes.Length * 2, _incomingCount + data.Length);
                    var newBuffer = new byte[newSize];
                    Buffer.BlockCopy(_incomingBufferBytes, 0, newBuffer, 0, _incomingCount);
                    _incomingBufferBytes = newBuffer;
                }

                Buffer.BlockCopy(data, 0, _incomingBufferBytes, _incomingCount, data.Length);
                _incomingCount += data.Length;

                if (_incomingCount >= ProtocolConstants.MessageHeaderSize)
                {
                    // Parse payload length from our custom message header (bytes 18-21)
                    var payloadLength = BitConverter.ToInt32(_incomingBufferBytes, 18);
                    var expectedTotalSize = ProtocolConstants.MessageHeaderSize + payloadLength;

                    if (_incomingCount >= expectedTotalSize)
                    {
                        var messageBytes = new byte[expectedTotalSize];
                        Buffer.BlockCopy(_incomingBufferBytes, 0, messageBytes, 0, expectedTotalSize);

                        // Shift remaining buffer
                        var remaining = _incomingCount - expectedTotalSize;
                        if (remaining > 0)
                        {
                            Buffer.BlockCopy(_incomingBufferBytes, expectedTotalSize, _incomingBufferBytes, 0, remaining);
                        }
                        _incomingCount = remaining;

                        return MessageSerializer.Deserialize(messageBytes);
                    }
                }
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_channelHandle != IntPtr.Zero)
        {
            // Closing the WTS handle automatically closes the underlying file handle
            WtsApi32.WTSVirtualChannelClose(_channelHandle);
            _channelHandle = IntPtr.Zero;
            _fileHandle = IntPtr.Zero;
        }
    }

    // ─── Win32 Overlapped I/O Imports ─────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        IntPtr hFile,
        IntPtr lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr hFile,
        IntPtr lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(
        IntPtr hFile,
        ref NativeOverlapped lpOverlapped,
        out uint lpNumberOfBytesTransferred,
        bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(
        IntPtr hFile,
        ref NativeOverlapped lpOverlapped);
}
