using System;
using System.Runtime.InteropServices;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// P/Invoke declarations for COM APIs used by the LocalServer model.
/// </summary>
internal static class NativeMethods
{
    // ─── COM Initialization ──────────────────────────────────────────

    public const uint COINIT_MULTITHREADED = 0x0;

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    public static extern void CoUninitialize();

    // ─── COM Class Object Registration ───────────────────────────────

    /// <summary>CLSCTX_LOCAL_SERVER — out-of-process COM server.</summary>
    public const uint CLSCTX_LOCAL_SERVER = 0x4;

    /// <summary>REGCLS_MULTIPLEUSE — multiple clients can connect.</summary>
    public const uint REGCLS_MULTIPLEUSE = 1;

    /// <summary>REGCLS_SUSPENDED — class object is registered but not activated until CoResumeClassObjects.</summary>
    public const uint REGCLS_SUSPENDED = 4;

    [DllImport("ole32.dll")]
    public static extern int CoRegisterClassObject(
        [In] ref Guid rclsid,
        [MarshalAs(UnmanagedType.Interface)] object pUnk,
        uint dwClsContext,
        uint flags,
        out uint lpdwRegister);

    [DllImport("ole32.dll")]
    public static extern int CoRevokeClassObject(uint dwRegister);

    [DllImport("ole32.dll")]
    public static extern int CoResumeClassObjects();

    // ─── HRESULT Constants ───────────────────────────────────────────

    public const int S_OK = 0;
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    public const int E_POINTER = unchecked((int)0x80004003);
}

/// <summary>
/// Standard COM IClassFactory interface.
/// </summary>
[ComImport]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(
        IntPtr pUnkOuter,
        [In] ref Guid riid,
        out IntPtr ppvObject);

    [PreserveSig]
    int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
}
