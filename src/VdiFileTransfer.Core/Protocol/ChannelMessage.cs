namespace VdiFileTransfer.Core.Protocol;

/// <summary>
/// Represents a single message in the VDI file transfer protocol.
/// All messages share a common header and carry a type-specific payload.
/// 
/// Wire format:
/// ┌──────────┬──────────┬────────────────┬────────────┬──────────────┐
/// │ Version  │ MsgType  │   TransferId   │ PayloadLen │   Payload    │
/// │ (1 byte) │ (1 byte) │  (16 bytes)    │ (4 bytes)  │ (N bytes)    │
/// └──────────┴──────────┴────────────────┴────────────┴──────────────┘
/// </summary>
public sealed class ChannelMessage
{
    /// <summary>
    /// Protocol version. Used for forward compatibility.
    /// </summary>
    public byte Version { get; init; } = ProtocolConstants.ProtocolVersion;

    /// <summary>
    /// The type of this message.
    /// </summary>
    public MessageType Type { get; init; }

    /// <summary>
    /// Unique identifier for the file transfer this message belongs to.
    /// Enables multiplexing multiple concurrent transfers over a single channel.
    /// </summary>
    public Guid TransferId { get; init; }

    /// <summary>
    /// The message payload. Contents depend on <see cref="Type"/>.
    /// </summary>
    public byte[] Payload { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// Creates a new message with the specified type and payload.
    /// </summary>
    public static ChannelMessage Create(MessageType type, Guid transferId, byte[] payload)
    {
        return new ChannelMessage
        {
            Version = ProtocolConstants.ProtocolVersion,
            Type = type,
            TransferId = transferId,
            Payload = payload ?? Array.Empty<byte>(),
        };
    }

    /// <summary>
    /// Creates a message with no payload (e.g., Ping, Pong).
    /// </summary>
    public static ChannelMessage Create(MessageType type, Guid transferId)
    {
        return Create(type, transferId, Array.Empty<byte>());
    }

    /// <summary>
    /// Creates a Ping message.
    /// </summary>
    public static ChannelMessage CreatePing()
    {
        return Create(MessageType.Ping, Guid.Empty);
    }

    /// <summary>
    /// Creates a Pong message.
    /// </summary>
    public static ChannelMessage CreatePong()
    {
        return Create(MessageType.Pong, Guid.Empty);
    }
}
