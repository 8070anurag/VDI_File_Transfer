using System.Collections.Concurrent;
using VdiFileTransfer.Core.Protocol;
using VdiFileTransfer.Server.WtsApi;

namespace VdiFileTransfer.Server.Services;

/// <summary>
/// Manages the DVC channel lifecycle: opening, message pump, dispatching,
/// and keep-alive ping/pong.
/// 
/// Runs a background message loop that reads from the channel and dispatches
/// messages to registered handlers.
/// </summary>
internal sealed class ChannelService : IDisposable
{
    private readonly WtsChannel _channel;
    private readonly ConcurrentDictionary<MessageType, Func<ChannelMessage, Task>> _handlers = new();
    private CancellationTokenSource? _loopCts;
    private Task? _messageLoopTask;
    private Task? _pingTask;
    private bool _disposed;

    /// <summary>
    /// Fired when the channel connects.
    /// </summary>
    public event Action? Connected;

    /// <summary>
    /// Fired when the channel disconnects (error or graceful close).
    /// </summary>
    public event Action<string>? Disconnected;

    /// <summary>
    /// Fired when a message is received that has no registered handler.
    /// </summary>
    public event Action<ChannelMessage>? UnhandledMessage;

    /// <summary>
    /// Whether the channel is currently connected.
    /// </summary>
    public bool IsConnected => _channel.IsConnected;

    public ChannelService()
    {
        _channel = new WtsChannel(ProtocolConstants.ChannelName);
    }

    /// <summary>
    /// Registers a handler for a specific message type.
    /// </summary>
    public void RegisterHandler(MessageType type, Func<ChannelMessage, Task> handler)
    {
        _handlers[type] = handler;
    }

    /// <summary>
    /// Opens the DVC and starts the message pump.
    /// </summary>
    public void Start()
    {
        _channel.Open();
        Connected?.Invoke();

        _loopCts = new CancellationTokenSource();

        // Start message pump
        _messageLoopTask = Task.Run(() => MessageLoopAsync(_loopCts.Token));

        // Start keep-alive ping
        _pingTask = Task.Run(() => PingLoopAsync(_loopCts.Token));
    }

    /// <summary>
    /// Sends a message over the channel.
    /// </summary>
    public async Task SendMessageAsync(ChannelMessage message, CancellationToken cancellationToken = default)
    {
        await _channel.SendMessageAsync(message, cancellationToken);
    }

    /// <summary>
    /// Stops the message pump and closes the channel.
    /// </summary>
    public async Task StopAsync()
    {
        _loopCts?.Cancel();

        if (_messageLoopTask != null)
        {
            try { await _messageLoopTask; } catch (OperationCanceledException) { }
        }

        if (_pingTask != null)
        {
            try { await _pingTask; } catch (OperationCanceledException) { }
        }

        _channel.Dispose();
    }

    /// <summary>
    /// Main message pump loop. Reads messages from the channel and dispatches to handlers.
    /// </summary>
    private async Task MessageLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ChannelMessage? message;
                try
                {
                    message = await _channel.ReceiveMessageAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Disconnected?.Invoke($"Channel read error: {ex.Message}");
                    break;
                }

                if (message == null)
                    continue; // Timeout — no data, loop back

                // Handle Ping/Pong internally
                if (message.Type == MessageType.Ping)
                {
                    await _channel.SendMessageAsync(ChannelMessage.CreatePong(), cancellationToken);
                    continue;
                }

                if (message.Type == MessageType.Pong)
                    continue; // Pong received — keep-alive confirmed

                // Dispatch to registered handler
                if (_handlers.TryGetValue(message.Type, out var handler))
                {
                    try
                    {
                        await handler(message);
                    }
                    catch (Exception ex)
                    {
                        // Send error back to the other side
                        var errorPayload = MessageSerializer.BuildErrorPayload(
                            TransferErrorCode.Unknown,
                            $"Handler error: {ex.Message}");
                        var errorMsg = ChannelMessage.Create(
                            MessageType.Error, message.TransferId, errorPayload);
                        try { await _channel.SendMessageAsync(errorMsg, cancellationToken); } catch { }
                    }
                }
                else
                {
                    UnhandledMessage?.Invoke(message);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Disconnected?.Invoke($"Message loop error: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends periodic Ping messages to keep the channel alive.
    /// </summary>
    private async Task PingLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(ProtocolConstants.PingIntervalMs, cancellationToken);
                try
                {
                    await _channel.SendMessageAsync(ChannelMessage.CreatePing(), cancellationToken);
                }
                catch
                {
                    // Ping failure — channel may be disconnected
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _channel.Dispose();
    }
}
