using System;
using System.Runtime.InteropServices;

namespace VdiFileTransfer.Client.ComInterop;

// ─── COM Interface Definitions ────────────────────────────────────────
// These are the standard RDP Dynamic Virtual Channel COM interfaces
// that mstsc.exe expects. Implemented by our plugin.

/// <summary>
/// IWTSPlugin — Main plugin interface loaded by the RDP client.
/// The RDP client calls Initialize/Connected/Disconnected/Terminated
/// during the session lifecycle.
/// </summary>
[ComImport]
[Guid("A1230201-1439-4E62-A414-190D0AC3D40E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSPlugin
{
    [PreserveSig]
    int Initialize([MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannelManager pChannelMgr);

    [PreserveSig]
    int Connected();

    [PreserveSig]
    int Disconnected(uint dwDisconnectCode);

    [PreserveSig]
    int Terminated();
}

/// <summary>
/// IWTSVirtualChannelManager — Provided by the RDP client.
/// Used to create listeners for incoming DVC connections.
/// </summary>
[ComImport]
[Guid("A1230205-D6A7-11D8-B9FD-000BDBD1F198")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSVirtualChannelManager
{
    [PreserveSig]
    int CreateListener(
        [MarshalAs(UnmanagedType.LPStr)] string pszChannelName,
        uint uFlags,
        [MarshalAs(UnmanagedType.Interface)] IWTSListenerCallback pListenerCallback,
        [MarshalAs(UnmanagedType.Interface)] out IWTSListener ppListener);
}

/// <summary>
/// IWTSListener — Created by CreateListener.
/// </summary>
[ComImport]
[Guid("A1230206-9A39-4D58-8674-CDB4DFF4E73B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSListener
{
    [PreserveSig]
    int GetConfiguration([MarshalAs(UnmanagedType.Interface)] out object ppPropertyBag);
}

/// <summary>
/// IWTSListenerCallback — Called when a new channel connection arrives.
/// </summary>
[ComImport]
[Guid("A1230203-D6A7-11D8-B9FD-000BDBD1F198")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSListenerCallback
{
    [PreserveSig]
    int OnNewChannelConnection(
        [MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannel pChannel,
        [MarshalAs(UnmanagedType.BStr)] string data,
        [MarshalAs(UnmanagedType.Bool)] out bool pbAccept,
        [MarshalAs(UnmanagedType.Interface)] out IWTSVirtualChannelCallback ppCallback);
}

/// <summary>
/// IWTSVirtualChannel — Represents an open DVC channel on the client side.
/// </summary>
[ComImport]
[Guid("A1230207-D6A7-11D8-B9FD-000BDBD1F198")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSVirtualChannel
{
    [PreserveSig]
    int Write(
        uint cbSize,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] byte[] pBuffer,
        IntPtr pReserved);

    [PreserveSig]
    int Close();
}

/// <summary>
/// IWTSVirtualChannelCallback — Receives data and close notifications
/// for an open channel.
/// </summary>
[ComImport]
[Guid("A1230204-D6A7-11D8-B9FD-000BDBD1F198")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWTSVirtualChannelCallback
{
    [PreserveSig]
    int OnDataReceived(
        uint cbSize,
        IntPtr pBuffer);

    [PreserveSig]
    int OnClose();
}
