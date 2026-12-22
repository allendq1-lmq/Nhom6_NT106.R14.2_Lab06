using System.Buffers.Binary;
using System.Text.Json;

namespace EntClinic.Protocol;

/// <summary>
/// Encodes and decodes custom length-prefixed TCP frames safely across sticky packets and partial reads.
/// Wire format: [4 bytes Length (Big-Endian, payload length only)] [1 byte MsgType] [Payload].
/// </summary>
public static class FrameCodec
{
    /// <summary>Fixed header size in bytes (4-byte length + 1-byte message type).</summary>
    public const int HeaderSize = 5;

    /// <summary>Maximum allowed payload size (16 MB) to guard against corrupted headers and memory exhaustion.</summary>
    public const int MaxPayloadSize = 16 * 1024 * 1024;

    /// <summary>Shared JSON serializer options using camelCase property naming.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Encodes a <see cref="PacketFrame"/> into its complete wire representation.</summary>
    public static byte[] Encode(PacketFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(frame.Payload);
        ValidateMsgType(frame.MsgType);
        ValidatePayloadLength(frame.Payload.Length);

        byte[] buffer = new byte[HeaderSize + frame.Payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), frame.Payload.Length);
        buffer[4] = (byte)frame.MsgType;
        if (frame.Payload.Length > 0)
        {
            Buffer.BlockCopy(frame.Payload, 0, buffer, HeaderSize, frame.Payload.Length);
        }

        return buffer;
    }

    /// <summary>Serializes a JSON DTO into a <see cref="PacketFrame"/>.</summary>
    public static PacketFrame CreateJsonFrame<T>(MsgType msgType, T value)
    {
        ValidateMsgType(msgType);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        return new PacketFrame(msgType, payload);
    }

    /// <summary>Deserializes a JSON payload from a <see cref="PacketFrame"/>.</summary>
    public static T DeserializeJson<T>(PacketFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        T? value = JsonSerializer.Deserialize<T>(frame.Payload, JsonOptions);
        return value ?? throw new InvalidDataException($"Failed to deserialize JSON payload as {typeof(T).Name}.");
    }

    /// <summary>Writes a framed packet to the stream and flushes it.</summary>
    public static async Task WriteFrameAsync(Stream stream, PacketFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] raw = Encode(frame);
        await stream.WriteAsync(raw, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads exactly one frame from the stream.
    /// Returns <c>null</c> only on a clean EOF before any header byte is read.
    /// </summary>
    public static async Task<PacketFrame?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = new byte[HeaderSize];
        int headerRead = await ReadExactlyOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < HeaderSize)
        {
            throw new EndOfStreamException($"Stream ended mid-header ({headerRead}/{HeaderSize} bytes read).");
        }

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var msgType = (MsgType)header[4];
        ValidatePayloadLength(payloadLength);
        ValidateMsgType(msgType);

        byte[] payload = payloadLength == 0 ? [] : new byte[payloadLength];
        if (payloadLength > 0)
        {
            int bodyRead = await ReadExactlyOrEofAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            if (bodyRead < payloadLength)
            {
                throw new EndOfStreamException($"Stream ended mid-payload ({bodyRead}/{payloadLength} bytes read).");
            }
        }

        return new PacketFrame(msgType, payload);
    }

    private static async Task<int> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return totalRead;
            }

            totalRead += read;
        }

        return totalRead;
    }

    private static void ValidatePayloadLength(int length)
    {
        if (length < 0 || length > MaxPayloadSize)
        {
            throw new InvalidDataException($"Payload length {length} is out of allowed range [0, {MaxPayloadSize}].");
        }
    }

    private static void ValidateMsgType(MsgType msgType)
    {
        if (msgType is not (MsgType.Command or MsgType.Response or MsgType.Event or MsgType.FileChunk))
        {
            throw new InvalidDataException($"Unsupported MsgType byte: 0x{(byte)msgType:X2}.");
        }
    }
}
