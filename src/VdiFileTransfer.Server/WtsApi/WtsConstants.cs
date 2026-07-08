namespace VdiFileTransfer.Server.WtsApi;

/// <summary>
/// Constants for the WTS Virtual Channel API.
/// </summary>
internal static class WtsConstants
{
    /// <summary>
    /// Specifies the current RDP session. Used as SessionId parameter.
    /// </summary>
    public const int WTS_CURRENT_SESSION = -1;

    /// <summary>
    /// Opens a Dynamic Virtual Channel (DVC) instead of a Static Virtual Channel (SVC).
    /// DVCs support longer channel names and multiplexing.
    /// </summary>
    public const int WTS_CHANNEL_OPTION_DYNAMIC = 0x00000001;

    /// <summary>
    /// Priority flag: high priority for the channel data.
    /// </summary>
    public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_HIGH = 0x00000004;

    /// <summary>
    /// Priority flag: medium priority for the channel data.
    /// </summary>
    public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_MED = 0x00000002;

    /// <summary>
    /// Priority flag: low priority for the channel data.
    /// </summary>
    public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_LOW = 0x00000000;

    /// <summary>
    /// Query type for obtaining a file handle from WTSVirtualChannelQuery.
    /// </summary>
    public const int WTSVirtualFileHandle = 1;

    /// <summary>
    /// Buffer size for reading from the virtual channel.
    /// Should be large enough to hold any single protocol message.
    /// </summary>
    public const int ReadBufferSize = 128 * 1024; // 128 KB
}
