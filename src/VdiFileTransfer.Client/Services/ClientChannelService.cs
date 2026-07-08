using System;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using VdiFileTransfer.Client.ComInterop;
using VdiFileTransfer.Core.Protocol;

namespace VdiFileTransfer.Client.Services;

/// <summary>
/// Client-side channel service that handles data received from the DVC plugin.
/// Processes protocol messages and delegates to handlers.
/// Supports both in-process (direct) and out-of-process (Named Pipe) connection modes.
/// </summary>
internal sealed class ClientChannelService : IDisposable
{
    private readonly ConcurrentDictionary<MessageType, Func<ChannelMessage, Task>> _handlers = new();
    private readonly bool _isInternal;
    private NamedPipeClientStream? _pipeClient;
    private readonly Channel<ChannelMessage> _messageQueue;
    private readonly Task _queueProcessorTask;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private byte[] _incomingBufferBytes = new byte[ProtocolConstants.MaxChunkSize * 2];
    private int _incomingCount = 0;
    private readonly SemaphoreSlim _writeSemaphore = new(1, 1);
    private bool _disposed;

    /// <summary>
    /// Whether the DVC channel is currently connected.
    /// </summary>
    public bool IsConnected
    {
        get
        {
            if (_isInternal)
                return DvcPlugin.IsChannelOpen;
            return _pipeClient?.IsConnected ?? false;
        }
    }

    public ClientChannelService(bool isInternal = false)
    {
        _isInternal = isInternal;
        _readCts = new CancellationTokenSource();

        _messageQueue = Channel.CreateUnbounded<ChannelMessage>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _queueProcessorTask = Task.Run(() => ProcessMessageQueueAsync(_readCts.Token));

        if (!_isInternal)
        {
            // Connect to the Named Pipe server running in mstsc.exe
            ConnectPipe();
        }
    }

    private void ConnectPipe()
    {
        try
        {
            _pipeClient = new NamedPipeClientStream(
                ".",
                "AccopsFileTxPipe",
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            Console.WriteLine("  Connecting to RDP DVC Plugin bridge...");
            // Timeout after 3 seconds if not running
            _pipeClient.Connect(3000);

            Console.WriteLine("  ✓ Connected to RDP DVC Plugin bridge.");

            // _readCts is initialized in constructor
            _readTask = Task.Run(() => ReadPipeLoopAsync(_readCts!.Token));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Failed to connect to RDP DVC Plugin. Please ensure that:\n" +
                "1. You are running this inside an active RDP session.\n" +
                "2. The COM plugin has been registered on the host machine using register-plugin.bat.",
                ex);
        }
    }

    private async Task ReadPipeLoopAsync(CancellationToken cancellationToken)
    {
        var headerBuffer = new byte[4];
        while (!cancellationToken.IsCancellationRequested && _pipeClient != null && _pipeClient.IsConnected)
        {
            try
            {
                var read = await _pipeClient.ReadAsync(headerBuffer, 0, 4, cancellationToken);
                if (read == 0) break; // Server disconnected

                var length = BitConverter.ToInt32(headerBuffer, 0);
                var payload = new byte[length];
                int totalRead = 0;
                while (totalRead < length)
                {
                    var bytesRead = await _pipeClient.ReadAsync(
                        payload, totalRead, length - totalRead, cancellationToken);
                    if (bytesRead == 0) break;
                    totalRead += bytesRead;
                }

                if (totalRead < length) break;

                OnDataReceived(payload);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break; // Pipe broken
            }
        }
    }

    /// <summary>
    /// Registers a handler for a specific message type.
    /// </summary>
    public void RegisterHandler(MessageType type, Func<ChannelMessage, Task> handler)
    {
        _handlers[type] = handler;
    }

    /// <summary>
    /// Sends a message over the DVC channel.
    /// </summary>
    public async Task SendMessageAsync(ChannelMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = MessageSerializer.Serialize(message);

        await _writeSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (_isInternal)
            {
                var hr = DvcPlugin.SendData(data);
                if (hr != 0)
                    throw new InvalidOperationException($"Failed to send data over DVC. HRESULT: 0x{hr:X8}");
            }
            else
            {
                if (_pipeClient == null || !_pipeClient.IsConnected)
                    throw new InvalidOperationException("Not connected to RDP DVC Plugin bridge.");

                // Combine length header + payload into single write to reduce syscall overhead
                var combined = new byte[4 + data.Length];
                BitConverter.TryWriteBytes(combined.AsSpan(0, 4), data.Length);
                Buffer.BlockCopy(data, 0, combined, 4, data.Length);
                await _pipeClient.WriteAsync(combined, 0, combined.Length, cancellationToken);
            }
        }
        finally
        {
            _writeSemaphore.Release();
        }
    }

    internal void RaiseInternalDataReceived(byte[] data)
    {
        if (_isInternal)
        {
            OnDataReceived(data);
        }
    }

    private void OnDataReceived(byte[] data)
    {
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

            while (_incomingCount >= ProtocolConstants.MessageHeaderSize)
            {
                // Parse payload length from the header (bytes 18-21)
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

                    ProcessCompleteMessage(messageBytes);
                }
                else
                {
                    break; // Wait for more fragments
                }
            }
        }
    }

    private void ProcessCompleteMessage(byte[] data)
    {
        if (!MessageSerializer.TryDeserialize(data, out var message) || message == null)
        {
            Console.WriteLine("  [WARN] Received malformed message, skipping.");
            return;
        }

        // Handle Ping/Pong internally
        if (message.Type == MessageType.Ping)
        {
            Task.Run(async () =>
            {
                try
                {
                    await SendMessageAsync(ChannelMessage.CreatePong(), CancellationToken.None);
                }
                catch { }
            });
            return;
        }

        if (message.Type == MessageType.Pong)
            return;

        // Queue message for non-blocking sequential processing
        _messageQueue.Writer.TryWrite(message);
    }

    private async Task ProcessMessageQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            var reader = _messageQueue.Reader;
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                while (reader.TryRead(out var message))
                {
                    if (_handlers.TryGetValue(message.Type, out var handler))
                    {
                        try
                        {
                            await handler(message);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"  [ERROR] Handler failed: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [ERROR] Queue processor failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _messageQueue.Writer.TryComplete();
        _readCts?.Cancel();
        _readCts?.Dispose();

        if (!_isInternal)
        {
            _pipeClient?.Dispose();
        }
    }
}
