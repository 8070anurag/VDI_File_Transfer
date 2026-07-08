using System.Runtime.InteropServices;

namespace VdiFileTransfer.Server.WtsApi;

/// <summary>
/// P/Invoke declarations for the Windows Terminal Services (WTS) API.
/// These functions are used to open, read, write, and close Dynamic Virtual Channels.
/// 
/// Documentation: https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/
/// </summary>
internal static class WtsApi32
{
    private const string DllName = "wtsapi32.dll";

    /// <summary>
    /// Opens a virtual channel for the specified session.
    /// For Dynamic Virtual Channels (DVC), use WTS_CHANNEL_OPTION_DYNAMIC flag.
    /// </summary>
    /// <param name="SessionId">Session ID. Use WTS_CURRENT_SESSION for the current session.</param>
    /// <param name="pVirtualName">Name of the virtual channel (max 8 chars for SVC, longer for DVC).</param>
    /// <param name="flags">Channel flags. Use WTS_CHANNEL_OPTION_DYNAMIC for DVC.</param>
    /// <returns>Handle to the virtual channel, or IntPtr.Zero on failure.</returns>
    [DllImport(DllName, CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr WTSVirtualChannelOpenEx(
        int SessionId,
        [MarshalAs(UnmanagedType.LPStr)] string pVirtualName,
        int flags);

    /// <summary>
    /// Writes data to a virtual channel.
    /// </summary>
    /// <param name="hChannelHandle">Handle from WTSVirtualChannelOpenEx.</param>
    /// <param name="Buffer">Data buffer to send.</param>
    /// <param name="Length">Number of bytes to write.</param>
    /// <param name="pBytesWritten">Receives the number of bytes actually written.</param>
    /// <returns>True on success.</returns>
    [DllImport(DllName, SetLastError = true)]
    public static extern bool WTSVirtualChannelWrite(
        IntPtr hChannelHandle,
        IntPtr Buffer,
        uint Length,
        out uint pBytesWritten);

    /// <summary>
    /// Reads data from a virtual channel.
    /// This is a blocking call — it will wait until data arrives or timeout expires.
    /// </summary>
    /// <param name="hChannelHandle">Handle from WTSVirtualChannelOpenEx.</param>
    /// <param name="TimeOut">Timeout in milliseconds. 0 = no timeout (blocking).</param>
    /// <param name="Buffer">Buffer to receive data into.</param>
    /// <param name="BufferSize">Size of the buffer.</param>
    /// <param name="pBytesRead">Receives the number of bytes actually read.</param>
    /// <returns>True on success.</returns>
    [DllImport(DllName, SetLastError = true)]
    public static extern bool WTSVirtualChannelRead(
        IntPtr hChannelHandle,
        uint TimeOut,
        IntPtr Buffer,
        uint BufferSize,
        out uint pBytesRead);

    /// <summary>
    /// Closes a virtual channel handle.
    /// </summary>
    /// <param name="hChannelHandle">Handle to close.</param>
    /// <returns>True on success.</returns>
    [DllImport(DllName, SetLastError = true)]
    public static extern bool WTSVirtualChannelClose(IntPtr hChannelHandle);

    /// <summary>
    /// Queries information about a virtual channel.
    /// Can be used to obtain a file handle for asynchronous I/O.
    /// </summary>
    /// <param name="hChannelHandle">Handle from WTSVirtualChannelOpenEx.</param>
    /// <param name="WTSVirtualClass">Query type (e.g., WTSVirtualFileHandle = 1).</param>
    /// <param name="ppBuffer">Receives a pointer to the result buffer.</param>
    /// <param name="pBytesReturned">Receives the size of the result.</param>
    /// <returns>True on success.</returns>
    [DllImport(DllName, SetLastError = true)]
    public static extern bool WTSVirtualChannelQuery(
        IntPtr hChannelHandle,
        int WTSVirtualClass,
        out IntPtr ppBuffer,
        out uint pBytesReturned);

    /// <summary>
    /// Frees memory allocated by WTSVirtualChannelQuery.
    /// </summary>
    /// <param name="pMemory">Pointer to free.</param>
    [DllImport(DllName)]
    public static extern void WTSFreeMemory(IntPtr pMemory);
}
