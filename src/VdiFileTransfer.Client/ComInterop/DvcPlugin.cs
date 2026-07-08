using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using VdiFileTransfer.Client.Services;
using VdiFileTransfer.Core.Protocol;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// RDP DVC Plugin implementation.
/// This COM object is loaded by mstsc.exe when an RDP session starts.
/// It registers a listener for the ACCOPS_FILETX channel and delegates
/// data handling to the DvcChannelCallback.
/// 
/// Incorporates a Named Pipe IPC server to bridge the separate CLI process
/// to the in-process DVC channel.
/// </summary>
[ComVisible(true)]
[Guid("B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D01")]
[ClassInterface(ClassInterfaceType.None)]
public sealed class DvcPlugin : IWTSPlugin, ICustomQueryInterface
{
    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr ppv)
    {
        Log($"QueryInterface called for IID: {iid}");
        ppv = IntPtr.Zero;
        return CustomQueryInterfaceResult.NotHandled;
    }

    private IWTSVirtualChannelManager? _channelManager;
    private DvcListenerCallback? _listenerCallback;

    private static readonly string DefaultReceiveDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "VdiTransfers");

    private static ClientChannelService? _internalChannelService;
    private static ClientFileTransferService? _internalFileTransferService;

    private static CancellationTokenSource? _pipeCts;
    private static Task? _pipeServerTask;
    private static bool _cliConnected;



    /// <summary>
    /// Event raised when the plugin is connected (RDP session established).
    /// </summary>
    public static event Action? PluginConnected;

    /// <summary>
    /// Event raised when the plugin is disconnected.
    /// </summary>
    public static event Action<int>? PluginDisconnected;

    /// <summary>
    /// Event raised when data is received on the channel (forwarded to the Named Pipe client).
    /// </summary>
    public static event Action<byte[]>? DataReceived;

    /// <summary>
    /// The active virtual channel (if connected).
    /// </summary>
    public static IWTSVirtualChannel? ActiveChannel { get; internal set; }

    /// <summary>
    /// Whether the channel is currently open.
    /// </summary>
    public static bool IsChannelOpen { get; internal set; }

    public int Initialize(IWTSVirtualChannelManager pChannelMgr)
    {
        Log("Initialize called.");
        _channelManager = pChannelMgr;

        // Create listener for our channel name
        _listenerCallback = new DvcListenerCallback();

        var hr = _channelManager.CreateListener(
            ProtocolConstants.ChannelName,
            0, // No special flags
            _listenerCallback,
            out _);

        Log($"CreateListener returned HRESULT: 0x{hr:X8}");

        if (hr != 0)
        {
            Console.Error.WriteLine($"  [ERROR] Failed to create DVC listener. HRESULT: 0x{hr:X8}");
            return hr;
        }

        Console.WriteLine($"  [DVC Plugin] Initialized. Listening on channel: {ProtocolConstants.ChannelName}");
        Log("Initialize succeeded.");
        return 0; // S_OK
    }

    public int Connected()
    {
        Log("Connected called.");
        Console.WriteLine("  [DVC Plugin] RDP session connected.");
        IsChannelOpen = true;

        try
        {
            // Initialize background auto-receive service
            _internalChannelService = new ClientChannelService(isInternal: true);
            _internalFileTransferService = new ClientFileTransferService(_internalChannelService, DefaultReceiveDir);
            Log("Services initialized.");

            StartPipeServer();
            Log("Pipe server started.");

            PluginConnected?.Invoke();
            Log("Connected completed successfully.");
        }
        catch (Exception ex)
        {
            Log($"Exception in Connected: {ex.Message}\n{ex.StackTrace}");
        }
        return 0;
    }

    public int Disconnected(uint dwDisconnectCode)
    {
        Log($"Disconnected called. Code: {dwDisconnectCode}");
        Console.WriteLine($"  [DVC Plugin] RDP session disconnected. Code: {dwDisconnectCode}");
        IsChannelOpen = false;
        ActiveChannel = null;

        StopPipeServer();

        _internalFileTransferService?.Dispose();
        _internalFileTransferService = null;
        _internalChannelService?.Dispose();
        _internalChannelService = null;

        PluginDisconnected?.Invoke((int)dwDisconnectCode);
        return 0;
    }

    public int Terminated()
    {
        Log("Terminated called.");
        Console.WriteLine("  [DVC Plugin] Plugin terminated.");
        IsChannelOpen = false;
        ActiveChannel = null;
        _channelManager = null;

        StopPipeServer();

        _internalFileTransferService?.Dispose();
        _internalFileTransferService = null;
        _internalChannelService?.Dispose();
        _internalChannelService = null;

        return 0;
    }

    private static readonly object _sendLock = new();

    public static int SendData(byte[] data)
    {
        if (ActiveChannel == null || !IsChannelOpen)
            return -1; // E_FAIL

        lock (_sendLock)
        {
            int hr = 0;
            const int maxRetries = 3;
            for (int i = 0; i < maxRetries; i++)
            {
                hr = ActiveChannel.Write((uint)data.Length, data, IntPtr.Zero);
                if (hr == 0)
                    return 0; // Success

                Log($"ActiveChannel.Write failed. HRESULT: 0x{hr:X8}. Retry {i + 1}/{maxRetries}...");
                Thread.Sleep(5);
            }

            Log($"[ERROR] ActiveChannel.Write failed after {maxRetries} retries. HRESULT: 0x{hr:X8}");
            return hr;
        }
    }

    /// <summary>
    /// Raises the DataReceived event (called by DvcChannelCallback).
    /// </summary>
    internal static void RaiseDataReceived(byte[] data)
    {
        if (_cliConnected)
        {
            // Route exclusively to the Named Pipe client (CLI)
            DataReceived?.Invoke(data);
        }
        else
        {
            // Route to internal background service for auto-receive
            _internalChannelService?.RaiseInternalDataReceived(data);
        }
    }

    // ─── Named Pipe IPC Server ──────────────────────────────────────────

    private static void StartPipeServer()
    {
        StopPipeServer();

        _pipeCts = new CancellationTokenSource();
        _pipeServerTask = Task.Run(() => RunPipeServerAsync(_pipeCts.Token));
    }

    private static void StopPipeServer()
    {
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();
        _pipeCts = null;
        _pipeServerTask = null;
        _cliConnected = false;
    }

    private static async Task RunPipeServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipeServer = new NamedPipeServerStream(
                    "AccopsFileTxPipe",
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 256 * 1024,  // 256KB read buffer for high throughput
                    outBufferSize: 256 * 1024); // 256KB write buffer

                await pipeServer.WaitForConnectionAsync(cancellationToken);

                _cliConnected = true;
                Console.WriteLine("  [DVC Plugin] Named Pipe client (CLI) connected.");

                // Use an unbounded channel to enqueue incoming bytes from COM to Named Pipe
                var pipeWriteQueue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });

                Action<byte[]> dataReceivedHandler = data =>
                {
                    pipeWriteQueue.Writer.TryWrite(data);
                };

                DataReceived += dataReceivedHandler;

                // Start background reader/writer loops
                using var pipeWriteCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var pipeWriterTask = Task.Run(async () =>
                {
                    try
                    {
                        var reader = pipeWriteQueue.Reader;
                        while (await reader.WaitToReadAsync(pipeWriteCts.Token))
                        {
                            while (reader.TryRead(out var data))
                            {
                                // Combine length header + payload into single write
                                var combined = new byte[4 + data.Length];
                                BitConverter.TryWriteBytes(combined.AsSpan(0, 4), data.Length);
                                Buffer.BlockCopy(data, 0, combined, 4, data.Length);
                                await pipeServer.WriteAsync(combined, 0, combined.Length, pipeWriteCts.Token);
                            }
                        }
                    }
                    catch
                    {
                        // Pipe broken or task canceled
                    }
                });

                try
                {
                    var headerBuffer = new byte[4];
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var read = await pipeServer.ReadAsync(headerBuffer, 0, 4, cancellationToken);
                        if (read == 0) break; // Client disconnected

                        var length = BitConverter.ToInt32(headerBuffer, 0);
                        var payload = new byte[length];
                        int totalRead = 0;
                        while (totalRead < length)
                        {
                            var bytesRead = await pipeServer.ReadAsync(
                                payload, totalRead, length - totalRead, cancellationToken);
                            if (bytesRead == 0) break;
                            totalRead += bytesRead;
                        }

                        if (totalRead < length) break;

                        // Forward to DVC channel
                        SendData(payload);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  [DVC Plugin] Pipe error: {ex.Message}");
                }
                finally
                {
                    DataReceived -= dataReceivedHandler;
                    _cliConnected = false;

                    pipeWriteQueue.Writer.TryComplete();
                    pipeWriteCts.Cancel();
                    try { await pipeWriterTask; } catch { }

                    if (pipeServer.IsConnected)
                    {
                        try { pipeServer.Disconnect(); } catch { }
                    }
                    Console.WriteLine("  [DVC Plugin] Named Pipe client disconnected.");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"RunPipeServerAsync outer exception: {ex.Message}");
                try { await Task.Delay(2000, cancellationToken); } catch { break; }
            }
        }
    }

    internal static void Log(string message)
    {
        try
        {
            var logPath = @"d:\vdifile\vdi_plugin_debug.log";
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
