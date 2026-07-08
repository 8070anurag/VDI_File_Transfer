using System.Text;

namespace VdiFileTransfer.Core.Protocol;

/// <summary>
/// Serializes and deserializes <see cref="ChannelMessage"/> instances to/from binary format.
/// Uses BinaryWriter/BinaryReader with little-endian encoding.
/// 
/// Thread-safe: all methods are stateless.
/// </summary>
public static class MessageSerializer
{
    /// <summary>
    /// Serializes a <see cref="ChannelMessage"/> to a byte array.
    /// </summary>
    /// <param name="message">The message to serialize.</param>
    /// <returns>The serialized bytes ready to send over the DVC.</returns>
    public static byte[] Serialize(ChannelMessage message)
    {
        var totalSize = ProtocolConstants.MessageHeaderSize + message.Payload.Length;
        using var ms = new MemoryStream(totalSize);
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        writer.Write(message.Version);
        writer.Write((byte)message.Type);
        writer.Write(message.TransferId.ToByteArray());
        writer.Write(message.Payload.Length);
        if (message.Payload.Length > 0)
        {
            writer.Write(message.Payload);
        }

        writer.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Deserializes a <see cref="ChannelMessage"/> from a byte array.
    /// </summary>
    /// <param name="data">The raw bytes received from the DVC.</param>
    /// <returns>The deserialized message.</returns>
    /// <exception cref="InvalidDataException">If the data is malformed or too short.</exception>
    public static ChannelMessage Deserialize(byte[] data)
    {
        if (data == null || data.Length < ProtocolConstants.MessageHeaderSize)
        {
            throw new InvalidDataException(
                $"Message too short. Expected at least {ProtocolConstants.MessageHeaderSize} bytes, got {data?.Length ?? 0}.");
        }

        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        var version = reader.ReadByte();
        var type = (MessageType)reader.ReadByte();
        var transferIdBytes = reader.ReadBytes(16);
        var transferId = new Guid(transferIdBytes);
        var payloadLength = reader.ReadInt32();

        if (payloadLength < 0 || payloadLength > ProtocolConstants.MaxChunkSize + 1024)
        {
            var hex = data != null ? BitConverter.ToString(data.Take(Math.Min(data.Length, 32)).ToArray()) : "null";
            throw new InvalidDataException(
                $"Invalid payload length: {payloadLength}. Max allowed: {ProtocolConstants.MaxChunkSize + 1024}. Hex (first 32B): {hex}");
        }

        byte[] payload;
        if (payloadLength > 0)
        {
            payload = reader.ReadBytes(payloadLength);
            if (payload.Length != payloadLength)
            {
                throw new InvalidDataException(
                    $"Incomplete payload. Expected {payloadLength} bytes, got {payload.Length}.");
            }
        }
        else
        {
            payload = Array.Empty<byte>();
        }

        return new ChannelMessage
        {
            Version = version,
            Type = type,
            TransferId = transferId,
            Payload = payload,
        };
    }

    /// <summary>
    /// Attempts to deserialize a message, returning false on failure.
    /// </summary>
    public static bool TryDeserialize(byte[] data, out ChannelMessage? message)
    {
        try
        {
            message = Deserialize(data);
            return true;
        }
        catch
        {
            message = null;
            return false;
        }
    }

    // ─── Payload Builders ──────────────────────────────────────────────

    /// <summary>
    /// Builds a FileRequest payload.
    /// </summary>
    public static byte[] BuildFileRequestPayload(
        TransferDirection direction, string fileName, long fileSize, string destinationPath)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write((byte)direction);
        writer.Write(fileName);
        writer.Write(fileSize);
        writer.Write(destinationPath);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a FileRequest payload.
    /// </summary>
    public static (TransferDirection Direction, string FileName, long FileSize, string DestinationPath)
        ParseFileRequestPayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var direction = (TransferDirection)reader.ReadByte();
        var fileName = reader.ReadString();
        var fileSize = reader.ReadInt64();
        var destinationPath = reader.ReadString();

        return (direction, fileName, fileSize, destinationPath);
    }

    /// <summary>
    /// Builds a FileHeader payload.
    /// </summary>
    public static byte[] BuildFileHeaderPayload(
        string fileName, long fileSize, string sha256Hash, 
        DateTime createdUtc, DateTime modifiedUtc, int chunkSize)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write(fileName);
        writer.Write(fileSize);
        writer.Write(sha256Hash);
        writer.Write(createdUtc.ToBinary());
        writer.Write(modifiedUtc.ToBinary());
        writer.Write(chunkSize);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a FileHeader payload.
    /// </summary>
    public static (string FileName, long FileSize, string Sha256Hash, 
        DateTime CreatedUtc, DateTime ModifiedUtc, int ChunkSize)
        ParseFileHeaderPayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var fileName = reader.ReadString();
        var fileSize = reader.ReadInt64();
        var sha256Hash = reader.ReadString();
        var createdUtc = DateTime.FromBinary(reader.ReadInt64());
        var modifiedUtc = DateTime.FromBinary(reader.ReadInt64());
        var chunkSize = reader.ReadInt32();

        return (fileName, fileSize, sha256Hash, createdUtc, modifiedUtc, chunkSize);
    }

    /// <summary>
    /// Builds a FileChunk payload (no per-chunk hash — integrity verified at end via full-file SHA-256).
    /// </summary>
    public static byte[] BuildFileChunkPayload(long sequenceNumber, byte[] data, int dataLength)
    {
        // Layout: [8B sequence] [4B dataLength] [data bytes]
        var totalSize = 8 + 4 + dataLength;
        var result = new byte[totalSize];
        BitConverter.TryWriteBytes(result.AsSpan(0, 8), sequenceNumber);
        BitConverter.TryWriteBytes(result.AsSpan(8, 4), dataLength);
        Buffer.BlockCopy(data, 0, result, 12, dataLength);
        return result;
    }

    /// <summary>
    /// Parses a FileChunk payload.
    /// </summary>
    public static (long SequenceNumber, byte[] Data) ParseFileChunkPayload(byte[] payload)
    {
        var sequenceNumber = BitConverter.ToInt64(payload, 0);
        var dataLength = BitConverter.ToInt32(payload, 8);
        var data = new byte[dataLength];
        Buffer.BlockCopy(payload, 12, data, 0, dataLength);
        return (sequenceNumber, data);
    }

    /// <summary>
    /// Builds a ChunkAck payload.
    /// </summary>
    public static byte[] BuildChunkAckPayload(long sequenceNumber, bool success)
    {
        using var ms = new MemoryStream(9);
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write(sequenceNumber);
        writer.Write(success);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a ChunkAck payload.
    /// </summary>
    public static (long SequenceNumber, bool Success) ParseChunkAckPayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var sequenceNumber = reader.ReadInt64();
        var success = reader.ReadBoolean();

        return (sequenceNumber, success);
    }

    /// <summary>
    /// Builds a TransferComplete payload.
    /// </summary>
    public static byte[] BuildTransferCompletePayload(string finalSha256Hash, long totalBytes)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write(finalSha256Hash);
        writer.Write(totalBytes);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a TransferComplete payload.
    /// </summary>
    public static (string FinalSha256Hash, long TotalBytes) ParseTransferCompletePayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var finalSha256Hash = reader.ReadString();
        var totalBytes = reader.ReadInt64();

        return (finalSha256Hash, totalBytes);
    }

    /// <summary>
    /// Builds an Error payload.
    /// </summary>
    public static byte[] BuildErrorPayload(TransferErrorCode errorCode, string message)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write((ushort)errorCode);
        writer.Write(message);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses an Error payload.
    /// </summary>
    public static (TransferErrorCode ErrorCode, string Message) ParseErrorPayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var errorCode = (TransferErrorCode)reader.ReadUInt16();
        var message = reader.ReadString();

        return (errorCode, message);
    }

    /// <summary>
    /// Builds a ResumeRequest payload.
    /// </summary>
    public static byte[] BuildResumeRequestPayload(
        long lastAcknowledgedSequence, string partialFileHash)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write(lastAcknowledgedSequence);
        writer.Write(partialFileHash);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a ResumeRequest payload.
    /// </summary>
    public static (long LastAcknowledgedSequence, string PartialFileHash)
        ParseResumeRequestPayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var lastAcknowledgedSequence = reader.ReadInt64();
        var partialFileHash = reader.ReadString();

        return (lastAcknowledgedSequence, partialFileHash);
    }

    /// <summary>
    /// Builds a ResumeResponse payload.
    /// </summary>
    public static byte[] BuildResumeResponsePayload(bool accepted, long resumeFromSequence)
    {
        using var ms = new MemoryStream(9);
        using var writer = new BinaryWriter(ms, Encoding.UTF8);

        writer.Write(accepted);
        writer.Write(resumeFromSequence);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a ResumeResponse payload.
    /// </summary>
    public static (bool Accepted, long ResumeFromSequence) ParseResumeResponsePayload(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, Encoding.UTF8);

        var accepted = reader.ReadBoolean();
        var resumeFromSequence = reader.ReadInt64();

        return (accepted, resumeFromSequence);
    }
}
