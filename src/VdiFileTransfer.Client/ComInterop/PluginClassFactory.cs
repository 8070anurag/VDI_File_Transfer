using System;
using System.Runtime.InteropServices;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// COM IClassFactory implementation that creates DvcPlugin instances.
/// When mstsc.exe activates the CLSID, COM calls CreateInstance on this factory
/// to obtain an IWTSPlugin object.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class PluginClassFactory : IClassFactory
{
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IWTSPlugin = new("A1230201-1439-4E62-A414-190D0AC3D40E");

    public int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;

        // Aggregation not supported
        if (pUnkOuter != IntPtr.Zero)
            return NativeMethods.CLASS_E_NOAGGREGATION;

        DvcPlugin.Log($"ClassFactory.CreateInstance called. riid={riid}");

        // Create the plugin instance
        var plugin = new DvcPlugin();

        // Get the COM interface pointer for the requested IID
        IntPtr punk = Marshal.GetIUnknownForObject(plugin);
        try
        {
            int hr = Marshal.QueryInterface(punk, ref riid, out ppvObject);
            DvcPlugin.Log($"ClassFactory.CreateInstance QueryInterface result: 0x{hr:X8}");
            return hr;
        }
        finally
        {
            Marshal.Release(punk);
        }
    }

    public int LockServer(bool fLock)
    {
        DvcPlugin.Log($"ClassFactory.LockServer({fLock})");
        return NativeMethods.S_OK;
    }
}
