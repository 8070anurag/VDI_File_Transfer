using VdiFileTransfer.Client.ComInterop;
using VdiFileTransfer.Client.Services;
using VdiFileTransfer.Core.Protocol;

namespace VdiFileTransfer.Client;

/// <summary>
/// Entry point for the VDI File Transfer Client.
/// Runs on the host machine. Operates in two modes:
///   1. COM mode — launched by mstsc.exe as a DVC plugin (no args)
///   2. CLI mode — launched by the user to send/receive files
/// </summary>
public static class Program
{
    private static readonly string DefaultReceiveDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "VdiTransfers");

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length > 0)
        {
            return await HandleCliAsync(args);
        }

        // Interactive mode
        return await RunInteractiveAsync();
    }

    // ─── CLI Mode ─────────────────────────────────────────────────

    private static async Task<int> HandleCliAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();

        switch (command)
        {
            case "register":
                return ComRegistration.Register() ? 0 : 1;

            case "unregister":
                return ComRegistration.Unregister() ? 0 : 1;

            case "serve":
                if (!args.Contains("--show"))
                {
                    HideConsoleWindow();
                }
                return RunComServer();

            case "send" when args.Length >= 2:
                return await SendFileCliAsync(args[1],
                    args.Length >= 3 ? args[2] : string.Empty);

            case "receive":
                var dir = args.Length >= 2 ? args[1] : DefaultReceiveDir;
                return await ReceiveCliAsync(dir);

            case "status":
                PrintStatus();
                return 0;

            case "--help" or "-h" or "help":
                PrintHelp();
                return 0;

            case "--version" or "-v":
                PrintVersion();
                return 0;

            default:
                Console.Error.WriteLine($"Unknown command: {command}");
                PrintHelp();
                return 1;
        }
    }

    private static async Task<int> SendFileCliAsync(string filePath, string destPath)
    {
        if (!File.Exists(filePath))
        {
            Console.Error.WriteLine($"  [ERROR] File not found: {filePath}");
            return 1;
        }

        try
        {
            PrintBanner();
            var channelService = new ClientChannelService();
            var transferService = new ClientFileTransferService(channelService, DefaultReceiveDir);

            transferService.ProgressUpdated += progress =>
            {
                Console.SetCursorPosition(0, Console.CursorTop);
                Console.Write(progress.RenderProgressBar());
            };

            Console.WriteLine($"  Sending: {Path.GetFileName(filePath)}");
            Console.WriteLine($"  Size: {new FileInfo(filePath).Length:N0} bytes");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var result = await transferService.SendFileAsync(filePath, destPath, cts.Token);
            PrintResult(result);

            channelService.Dispose();
            transferService.Dispose();
            return result.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> ReceiveCliAsync(string destDir)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            PrintBanner();

            var channelService = new ClientChannelService();
            var transferService = new ClientFileTransferService(channelService, destDir);

            transferService.ProgressUpdated += progress =>
            {
                Console.SetCursorPosition(0, Console.CursorTop);
                Console.Write(progress.RenderProgressBar());
            };

            transferService.TransferCompleted += result => PrintResult(result);

            Console.WriteLine($"  Waiting for incoming file transfers...");
            Console.WriteLine($"  Save directory: {destDir}");
            Console.WriteLine($"  Press Ctrl+C to stop.");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }

            channelService.Dispose();
            transferService.Dispose();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
    }

    // ─── COM Server Mode ─────────────────────────────────────────

    private static int RunComServer()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        PrintBanner();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  COM LocalServer mode — waiting for mstsc.exe activation...");
        Console.WriteLine("  Press Ctrl+C to stop.");
        Console.ResetColor();
        Console.WriteLine();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            using var server = new LocalServer();
            server.Start();

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("  ✓ COM server ready. Open mstsc.exe and connect.");
            Console.ResetColor();

            server.WaitForShutdown(cts.Token);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            Console.ResetColor();
            return 1;
        }

        Console.WriteLine("\n  COM server stopped.");
        return 0;
    }

    // ─── Interactive Mode ─────────────────────────────────────────

    private static async Task<int> RunInteractiveAsync()
    {
        while (true)
        {
            Console.Clear();
            PrintBanner();
            PrintMenu();

            var choice = Console.ReadLine()?.Trim();

            switch (choice)
            {
                case "1":
                    await InteractiveSendFileAsync();
                    break;
                case "2":
                    await InteractiveReceiveAsync();
                    break;
                case "3":
                    PrintConnectionStatus();
                    break;
                case "4":
                    RegisterPlugin();
                    break;
                case "5":
                    UnregisterPlugin();
                    break;
                case "6":
                case "exit":
                case "q":
                    Console.WriteLine("  Goodbye!");
                    return 0;
                default:
                    Console.WriteLine("  Invalid option. Press Enter to try again.");
                    Console.ReadLine();
                    break;
            }
        }
    }

    private static async Task InteractiveSendFileAsync()
    {
        Console.Write("\n  File path to send: ");
        var filePath = Console.ReadLine()?.Trim().Trim('"');

        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            Console.WriteLine("  [ERROR] File not found.");
            WaitForEnter();
            return;
        }

        Console.Write("  Destination path in VDI (leave empty for default): ");
        var destPath = Console.ReadLine()?.Trim() ?? string.Empty;

        try
        {
            var channelService = new ClientChannelService();
            var transferService = new ClientFileTransferService(channelService, DefaultReceiveDir);

            transferService.ProgressUpdated += progress =>
            {
                Console.SetCursorPosition(0, Console.CursorTop);
                Console.Write(progress.RenderProgressBar());
            };

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var result = await transferService.SendFileAsync(filePath, destPath, cts.Token);
            PrintResult(result);

            channelService.Dispose();
            transferService.Dispose();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [ERROR] {ex.Message}");
        }

        WaitForEnter();
    }

    private static async Task InteractiveReceiveAsync()
    {
        Console.Write($"\n  Save directory (default: {DefaultReceiveDir}): ");
        var destDir = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(destDir)) destDir = DefaultReceiveDir;

        try
        {
            Directory.CreateDirectory(destDir);
            var channelService = new ClientChannelService();
            var transferService = new ClientFileTransferService(channelService, destDir);

            transferService.ProgressUpdated += progress =>
            {
                Console.SetCursorPosition(0, Console.CursorTop);
                Console.Write(progress.RenderProgressBar());
            };

            transferService.TransferCompleted += result => PrintResult(result);

            Console.WriteLine($"\n  Waiting for incoming transfers... (Press Ctrl+C to stop)");

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }

            channelService.Dispose();
            transferService.Dispose();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [ERROR] {ex.Message}");
        }

        WaitForEnter();
    }

    private static void RegisterPlugin()
    {
        Console.WriteLine();
        ComRegistration.Register();
        WaitForEnter();
    }

    private static void UnregisterPlugin()
    {
        Console.WriteLine();
        ComRegistration.Unregister();
        WaitForEnter();
    }

    // ─── UI Rendering ─────────────────────────────────────────────

    private static void PrintBanner()
    {
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine();
        Console.WriteLine("  ╔══════════════════════════════════════════════════════════╗");
        Console.WriteLine("  ║       VDI FILE TRANSFER v1.0 — Virtual Channel          ║");
        Console.WriteLine("  ║             Client-Side (Host Machine)                  ║");
        Console.WriteLine("  ╠══════════════════════════════════════════════════════════╣");
        Console.WriteLine("  ║  Protocol: RDP Dynamic Virtual Channel (DVC)            ║");
        Console.WriteLine("  ║  Channel:  ACCOPS_FILETX                                ║");
        Console.WriteLine("  ║  Max Size: 5 GB | Chunk: 60 KB | SHA-256 Integrity      ║");
        Console.WriteLine("  ╚══════════════════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine();
    }

    private static void PrintMenu()
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("  ══════════════════════════════════════════════════════════");
        Console.ResetColor();
        Console.WriteLine("  1. Send File to VDI");
        Console.WriteLine("  2. Receive File from VDI");
        Console.WriteLine("  3. Connection Status");
        Console.WriteLine("  4. Register Plugin (Run as Admin)");
        Console.WriteLine("  5. Unregister Plugin (Run as Admin)");
        Console.WriteLine("  6. Exit");
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("  ══════════════════════════════════════════════════════════");
        Console.ResetColor();
        Console.Write("\n  Select an option [1-6]: ");
    }

    private static void PrintResult(Core.Models.TransferResult result)
    {
        Console.WriteLine();
        if (result.Success)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("  ═══════════════════════════════════════");
            Console.WriteLine("  ✓ TRANSFER COMPLETE");
            Console.WriteLine($"  Bytes: {result.BytesTransferred:N0}");
            Console.WriteLine($"  Time:  {result.Duration.TotalSeconds:0.#}s");
            Console.WriteLine($"  Speed: {result.FormattedSpeed}");
            Console.WriteLine("  ═══════════════════════════════════════");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("  ═══════════════════════════════════════");
            Console.WriteLine("  ✗ TRANSFER FAILED");
            Console.WriteLine($"  Error: {result.ErrorMessage}");
            Console.WriteLine("  ═══════════════════════════════════════");
        }
        Console.ResetColor();
    }

    private static void PrintConnectionStatus()
    {
        Console.WriteLine();
        bool isConnected = false;
        try
        {
            using var channelService = new ClientChannelService();
            isConnected = channelService.IsConnected;
        }
        catch
        {
            // Failed to connect to pipe
        }

        Console.WriteLine($"  DVC Plugin Connected: {isConnected}");
        Console.WriteLine($"  Plugin Registered:    {ComRegistration.IsRegistered()}");
        Console.WriteLine($"  Channel Name:         {ProtocolConstants.ChannelName}");
        Console.WriteLine($"  Protocol Version:     {ProtocolConstants.ProtocolVersion}");
        Console.WriteLine();
        WaitForEnter();
    }

    private static void PrintStatus()
    {
        PrintBanner();
        PrintConnectionStatus();
    }

    private static void PrintHelp()
    {
        PrintVersion();
        Console.WriteLine();
        Console.WriteLine("USAGE:");
        Console.WriteLine("  vdi-transfer-client [COMMAND] [OPTIONS]");
        Console.WriteLine();
        Console.WriteLine("COMMANDS:");
        Console.WriteLine("  register                     Register COM plugin (per-user, no admin)");
        Console.WriteLine("  unregister                   Unregister COM plugin");
        Console.WriteLine("  serve                        Start COM server (run before mstsc.exe)");
        Console.WriteLine("  send <filepath> [destpath]   Send a file to the VDI");
        Console.WriteLine("  receive [destdir]            Receive files from the VDI");
        Console.WriteLine("  status                       Show connection status");
        Console.WriteLine("  help                         Show this help message");
        Console.WriteLine();
        Console.WriteLine("EXAMPLES:");
        Console.WriteLine("  vdi-transfer-client register");
        Console.WriteLine("  vdi-transfer-client serve");
        Console.WriteLine("  vdi-transfer-client send C:\\Documents\\Report.pdf");
        Console.WriteLine("  vdi-transfer-client receive D:\\Downloads");
        Console.WriteLine();
        Console.WriteLine("WORKFLOW:");
        Console.WriteLine("  1. register        (one-time setup)");
        Console.WriteLine("  2. serve           (keep running in a terminal)");
        Console.WriteLine("  3. Connect mstsc   (plugin loads automatically)");
    }

    private static void PrintVersion()
    {
        Console.WriteLine("VDI File Transfer v1.0.0 — Virtual Channel Client");
        Console.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
    }

    private static void WaitForEnter()
    {
        Console.Write("\n  Press Enter to continue...");
        Console.ReadLine();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_HIDE = 0;

    private static void HideConsoleWindow()
    {
        try
        {
            var hWnd = GetConsoleWindow();
            if (hWnd != IntPtr.Zero)
            {
                ShowWindow(hWnd, SW_HIDE);
            }
        }
        catch { }
    }
}
