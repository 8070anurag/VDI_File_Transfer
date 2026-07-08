using System.Runtime.InteropServices;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// Channel callback — receives data from the server via the DVC
/// and handles channel close notifications.
/// </summary>
[ComVisible(true)]
[Guid("B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D03")]
[ClassInterface(ClassInterfaceType.None)]
public sealed class DvcChannelCallback : IWTSVirtualChannelCallback
{
    private readonly IWTSVirtualChannel _channel;

    public DvcChannelCallback(IWTSVirtualChannel channel)
    {
        _channel = channel;
    }

    public int OnDataReceived(uint cbSize, IntPtr pBuffer)
    {
        if (cbSize == 0 || pBuffer == IntPtr.Zero)
            return 0;

        // Copy exact bytes using Marshal.Copy from unmanaged memory
        var data = new byte[cbSize];
        Marshal.Copy(pBuffer, data, 0, (int)cbSize);

        // Dispatch to the plugin's data handler
        DvcPlugin.RaiseDataReceived(data);

        return 0; // S_OK
    }

    public int OnClose()
    {
        Console.WriteLine("  [DVC] Channel closed.");
        DvcPlugin.IsChannelOpen = false;
        DvcPlugin.ActiveChannel = null;
        return 0; // S_OK
    }
}
