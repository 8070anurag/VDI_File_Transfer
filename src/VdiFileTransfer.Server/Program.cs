using VdiFileTransfer.Core.Protocol;
using VdiFileTransfer.Core.Transfer;
using VdiFileTransfer.Server.Services;

namespace VdiFileTransfer.Server;

/// <summary>
/// Entry point for the VDI File Transfer Server.
/// Runs inside the RDP/VDI session and communicates with the host via DVC.
/// 
/// Supports both interactive menu mode and CLI arguments.
/// </summary>
public static class Program
{
    private static ChannelService? _channelService;
    private static FileTransferService? _fileTransferService;
    private static readonly string DefaultReceiveDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "VdiTransfers");

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length > 0)
        {
            return await HandleCliAsync(args);
        }

        return await RunInteractiveAsync();
    }

    // ─── CLI Mode ─────────────────────────────────────────────────

    private static async Task<int> HandleCliAsync(string[] args)
    {
        var command = args[0].ToLowerInvariant();

        switch (command)
        {
            case "send" when args.Length >= 2:
                return await SendFileCliAsync(args[1],
                    args.Length >= 3 ? args[2] : string.Empty);

            case "receive" when args.Length >= 2:
                return await ReceiveFileCliAsync(args[1]);

            case "send-dir" when args.Length >= 2:
                return await SendDirectoryCliAsync(args[1],
                    args.Length >= 3 ? args[2] : string.Empty);

            case "listen":
                var dir = args.Length >= 2 ? args[1] : DefaultReceiveDir;
                return await ListenCliAsync(dir);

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
            InitializeServices();
            PrintBanner();
            Console.WriteLine($"  Sending: {Path.GetFileName(filePath)}");
            Console.WriteLine($"  Size: {new FileInfo(filePath).Length:N0} bytes");
            Console.WriteLine($"  Destination: {(string.IsNullOrEmpty(destPath) ? "(client default)" : destPath)}");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var result = await _fileTransferService!.SendFileAsync(filePath, destPath, cts.Token);
            PrintResult(result);
            return result.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static async Task<int> ReceiveFileCliAsync(string destDir)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            InitializeServices();
            PrintBanner();
            Console.WriteLine($"  Waiting for incoming file transfer...");
            Console.WriteLine($"  Save directory: {destDir}");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            await _fileTransferService!.ListenForTransfersAsync(destDir, cts.Token);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static async Task<int> SendDirectoryCliAsync(string dirPath, string destPath)
    {
        if (!Directory.Exists(dirPath))
        {
            Console.Error.WriteLine($"  [ERROR] Directory not found: {dirPath}");
            return 1;
        }

        try
        {
            InitializeServices();
            PrintBanner();

            var files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
            Console.WriteLine($"  Sending directory: {dirPath}");
            Console.WriteLine($"  Files found: {files.Length}");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            int successCount = 0;
            int failCount = 0;

            foreach (var file in files)
            {
                var relativePath = Path.GetRelativePath(dirPath, file);
                Console.WriteLine($"  [{successCount + failCount + 1}/{files.Length}] {relativePath}");

                var result = await _fileTransferService!.SendFileAsync(
                    file,
                    string.IsNullOrEmpty(destPath) ? relativePath : Path.Combine(destPath, relativePath),
                    cts.Token);

                if (result.Success)
                    successCount++;
                else
                    failCount++;
            }

            Console.WriteLine();
            Console.WriteLine($"  ═══════════════════════════════════");
            Console.WriteLine($"  Directory transfer complete.");
            Console.WriteLine($"  Succeeded: {successCount}  Failed: {failCount}");
            Console.WriteLine($"  ═══════════════════════════════════");

            return failCount == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static async Task<int> ListenCliAsync(string destDir)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            InitializeServices();
            PrintBanner();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            await _fileTransferService!.ListenForTransfersAsync(destDir, cts.Token);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [FATAL] {ex.Message}");
            return 1;
        }
        finally
        {
            await CleanupAsync();
        }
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
                    await InteractiveReceiveFileAsync();
                    break;
                case "3":
                    await InteractiveSendDirectoryAsync();
                    break;
                case "4":
                    await InteractiveListenAsync();
                    break;
                case "5":
                    PrintConnectionStatus();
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

        Console.Write("  Destination path on host (leave empty for default): ");
        var destPath = Console.ReadLine()?.Trim() ?? string.Empty;

        try
        {
            InitializeServices();
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var result = await _fileTransferService!.SendFileAsync(filePath, destPath, cts.Token);
            PrintResult(result);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [ERROR] {ex.Message}");
        }
        finally
        {
            await CleanupAsync();
        }

        WaitForEnter();
    }

    private static async Task InteractiveReceiveFileAsync()
    {
        Console.Write($"\n  Save directory (default: {DefaultReceiveDir}): ");
        var destDir = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(destDir)) destDir = DefaultReceiveDir;

        try
        {
            Directory.CreateDirectory(destDir);
            InitializeServices();
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            await _fileTransferService!.ListenForTransfersAsync(destDir, cts.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [ERROR] {ex.Message}");
        }
        finally
        {
            await CleanupAsync();
        }

        WaitForEnter();
    }

    private static async Task InteractiveSendDirectoryAsync()
    {
        Console.Write("\n  Directory path to send: ");
        var dirPath = Console.ReadLine()?.Trim().Trim('"');

        if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath))
        {
            Console.WriteLine("  [ERROR] Directory not found.");
            WaitForEnter();
            return;
        }

        Console.Write("  Destination path on host (leave empty for default): ");
        var destPath = Console.ReadLine()?.Trim() ?? string.Empty;

        try
        {
            InitializeServices();
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
            Console.WriteLine($"  Found {files.Length} files. Sending...");

            foreach (var file in files)
            {
                var relativePath = Path.GetRelativePath(dirPath, file);
                var result = await _fileTransferService!.SendFileAsync(
                    file,
                    string.IsNullOrEmpty(destPath) ? relativePath : Path.Combine(destPath, relativePath),
                    cts.Token);
                Console.WriteLine($"    {(result.Success ? "✓" : "✗")} {relativePath}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [ERROR] {ex.Message}");
        }
        finally
        {
            await CleanupAsync();
        }

        WaitForEnter();
    }

    private static async Task InteractiveListenAsync()
    {
        Console.Write($"\n  Save directory (default: {DefaultReceiveDir}): ");
        var destDir = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(destDir)) destDir = DefaultReceiveDir;

        try
        {
            Directory.CreateDirectory(destDir);
            InitializeServices();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            await _fileTransferService!.ListenForTransfersAsync(destDir, cts.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [ERROR] {ex.Message}");
        }
        finally
        {
            await CleanupAsync();
        }

        WaitForEnter();
    }

    // ─── Service Initialization ───────────────────────────────────

    private static void InitializeServices()
    {
        _channelService = new ChannelService();
        _fileTransferService = new FileTransferService(_channelService);

        _fileTransferService.ProgressUpdated += progress =>
        {
            Console.SetCursorPosition(0, Console.CursorTop);
            Console.Write(progress.RenderProgressBar());
        };

        _fileTransferService.TransferCompleted += result =>
        {
            Console.WriteLine();
            PrintResult(result);
        };

        _channelService.Connected += () =>
            Console.WriteLine("  ✓ Virtual channel connected.");

        _channelService.Disconnected += reason =>
            Console.WriteLine($"  ✗ Channel disconnected: {reason}");

        _channelService.Start();
    }

    private static async Task CleanupAsync()
    {
        if (_channelService != null)
        {
            await _channelService.StopAsync();
            _channelService.Dispose();
            _channelService = null;
        }

        _fileTransferService?.Dispose();
        _fileTransferService = null;
    }

    // ─── UI Rendering ─────────────────────────────────────────────

    private static void PrintBanner()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine();
        Console.WriteLine("  ╔══════════════════════════════════════════════════════════╗");
        Console.WriteLine("  ║         VDI FILE TRANSFER v1.0 — Virtual Channel        ║");
        Console.WriteLine("  ║               Server-Side (Inside VDI)                  ║");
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
        Console.WriteLine("  1. Send File to Host");
        Console.WriteLine("  2. Receive File from Host");
        Console.WriteLine("  3. Send Directory to Host");
        Console.WriteLine("  4. Listen for Incoming Transfers");
        Console.WriteLine("  5. Connection Status");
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
        Console.WriteLine($"  Channel Connected: {_channelService?.IsConnected ?? false}");
        Console.WriteLine($"  Active Transfers:  {_fileTransferService?.ActiveTransferCount ?? 0}");
        Console.WriteLine($"  Channel Name:      {ProtocolConstants.ChannelName}");
        Console.WriteLine($"  Protocol Version:  {ProtocolConstants.ProtocolVersion}");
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
        Console.WriteLine("  vdi-transfer [COMMAND] [OPTIONS]");
        Console.WriteLine();
        Console.WriteLine("COMMANDS:");
        Console.WriteLine("  send <filepath> [destpath]    Send a file to the host machine");
        Console.WriteLine("  receive <destdir>             Wait for a file from the host");
        Console.WriteLine("  send-dir <dirpath> [destpath] Send an entire directory");
        Console.WriteLine("  listen [destdir]              Listen for incoming transfers");
        Console.WriteLine("  status                        Show connection status");
        Console.WriteLine("  help                          Show this help message");
        Console.WriteLine();
        Console.WriteLine("EXAMPLES:");
        Console.WriteLine("  vdi-transfer send C:\\Report.pdf");
        Console.WriteLine("  vdi-transfer send C:\\Report.pdf D:\\Downloads\\");
        Console.WriteLine("  vdi-transfer send-dir C:\\Project D:\\Backup\\Project");
        Console.WriteLine("  vdi-transfer receive D:\\Downloads");
        Console.WriteLine("  vdi-transfer listen");
        Console.WriteLine();
        Console.WriteLine("NOTE: Must be run inside an active RDP/VDI session with the");
        Console.WriteLine("      client plugin registered on the host machine.");
    }

    private static void PrintVersion()
    {
        Console.WriteLine("VDI File Transfer v1.0.0 — Virtual Channel Server");
        Console.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
    }

    private static void WaitForEnter()
    {
        Console.Write("\n  Press Enter to continue...");
        Console.ReadLine();
    }
}
