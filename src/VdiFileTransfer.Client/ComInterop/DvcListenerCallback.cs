using System.Runtime.InteropServices;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// Listener callback — called by the RDP client when the server opens
/// a new DVC channel connection matching our registered channel name.
/// </summary>
[ComVisible(true)]
[Guid("B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D02")]
[ClassInterface(ClassInterfaceType.None)]
public sealed class DvcListenerCallback : IWTSListenerCallback
{
    public int OnNewChannelConnection(
        IWTSVirtualChannel pChannel,
        string data,
        out bool pbAccept,
        out IWTSVirtualChannelCallback ppCallback)
    {
        Console.WriteLine("  [DVC] New channel connection received.");

        // Accept the connection
        pbAccept = true;

        // Create a callback to handle data on this channel
        var channelCallback = new DvcChannelCallback(pChannel);
        ppCallback = channelCallback;

        // Store the active channel reference
        DvcPlugin.ActiveChannel = pChannel;
        DvcPlugin.IsChannelOpen = true;

        Console.WriteLine("  [DVC] Channel connection accepted.");
        return 0; // S_OK
    }
}
