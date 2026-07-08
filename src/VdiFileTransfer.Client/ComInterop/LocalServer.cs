using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// COM LocalServer helper.
/// Initializes COM in MTA mode, registers the DvcPlugin class factory with
/// CoRegisterClassObject, and blocks until shutdown is requested.
/// 
/// This is the key piece that makes mstsc.exe able to activate our .NET
/// COM object out-of-process.
/// </summary>
internal sealed class LocalServer : IDisposable
{
    private uint _registrationCookie;
    private bool _comInitialized;
    private bool _disposed;

    /// <summary>
    /// Starts the COM LocalServer:
    /// 1. Initialize COM (MTA)
    /// 2. Register DvcPlugin class factory with COM runtime
    /// </summary>
    public void Start()
    {
        DvcPlugin.Log("LocalServer: Initializing COM (MTA)...");

        int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_MULTITHREADED);
        if (hr < 0)
        {
            // S_FALSE (1) means COM was already initialized — that's OK
            if (hr != 1)
                Marshal.ThrowExceptionForHR(hr);
        }
        _comInitialized = true;
        DvcPlugin.Log("LocalServer: COM initialized.");

        // Register the class factory
        var clsid = new Guid("B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D01");
        var factory = new PluginClassFactory();

        DvcPlugin.Log($"LocalServer: Registering class object with CLSID {clsid:B}...");

        hr = NativeMethods.CoRegisterClassObject(
            ref clsid,
            factory,
            NativeMethods.CLSCTX_LOCAL_SERVER,
            NativeMethods.REGCLS_MULTIPLEUSE | NativeMethods.REGCLS_SUSPENDED,
            out _registrationCookie);

        if (hr != 0)
        {
            DvcPlugin.Log($"LocalServer: CoRegisterClassObject failed: 0x{hr:X8}");
            Marshal.ThrowExceptionForHR(hr);
        }

        DvcPlugin.Log($"LocalServer: Class object registered. Cookie={_registrationCookie}");

        // Resume class objects — makes them available for activation
        hr = NativeMethods.CoResumeClassObjects();
        if (hr != 0)
        {
            DvcPlugin.Log($"LocalServer: CoResumeClassObjects failed: 0x{hr:X8}");
            Marshal.ThrowExceptionForHR(hr);
        }

        DvcPlugin.Log("LocalServer: Class objects resumed. Ready for activation.");
    }

    /// <summary>
    /// Blocks the current thread until the cancellation token is triggered.
    /// The COM server remains active during this time.
    /// </summary>
    public void WaitForShutdown(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.WaitHandle.WaitOne();
        }
        catch (OperationCanceledException)
        {
            // Expected — user pressed Ctrl+C
        }

        DvcPlugin.Log("LocalServer: Shutdown requested.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_registrationCookie != 0)
        {
            DvcPlugin.Log($"LocalServer: Revoking class object (cookie={_registrationCookie})...");
            NativeMethods.CoRevokeClassObject(_registrationCookie);
            _registrationCookie = 0;
        }

        if (_comInitialized)
        {
            NativeMethods.CoUninitialize();
            _comInitialized = false;
            DvcPlugin.Log("LocalServer: COM uninitialized.");
        }
    }
}
