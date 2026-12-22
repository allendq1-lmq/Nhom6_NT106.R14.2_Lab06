using System.Buffers.Binary;
using System.Text.Json;

namespace EntClinic.Protocol;

/// <summary>
/// Binary payload format for <see cref="MsgType.FileChunk"/> packets:
/// [4 bytes MetaLength (Big-Endian)] [JSON FileChunkMetadata] [Raw Chunk Bytes].
/// </summary>
public sealed record FileChunkPacket(
    string RequestId,
    string VisitId,
    string FileName,
    string FileCategory,
    int ChunkIndex,
    int TotalChunks,
    long TotalSize,
    string Sha256,
    byte[] Data)
{
    /// <summary>Default chunk size (64 KB) for streaming heavy medical images without blocking control frames.</summary>
    public const int DefaultChunkSize = 64 * 1024;

    /// <summary>Maximum allowed metadata JSON size inside a file chunk packet.</summary>
    public const int MaxMetadataSize = 16 * 1024;

    private sealed record FileChunkMetadata(
        string RequestId,
        string VisitId,
        string FileName,
        string FileCategory,
        int ChunkIndex,
        int TotalChunks,
        long TotalSize,
        string Sha256);

    /// <summary>Encodes metadata and raw chunk bytes into a single frame payload.</summary>
    public byte[] ToPayload()
    {
        var metadata = new FileChunkMetadata(
            RequestId,
            VisitId,
            FileName,
            FileCategory,
            ChunkIndex,
            TotalChunks,
            TotalSize,
            Sha256);

        byte[] metaBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, FrameCodec.JsonOptions);
        if (metaBytes.Length > MaxMetadataSize)
        {
            throw new InvalidDataException($"Chunk metadata exceeds maximum size ({MaxMetadataSize} bytes).");
        }

        byte[] payload = new byte[4 + metaBytes.Length + Data.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), metaBytes.Length);
        Buffer.BlockCopy(metaBytes, 0, payload, 4, metaBytes.Length);
        if (Data.Length > 0)
        {
            Buffer.BlockCopy(Data, 0, payload, 4 + metaBytes.Length, Data.Length);
        }

        return payload;
    }

    /// <summary>Decodes metadata and raw chunk bytes from a <see cref="MsgType.FileChunk"/> payload.</summary>
    public static FileChunkPacket FromPayload(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length < 4)
        {
            throw new InvalidDataException("FileChunk payload is too short to contain metadata length.");
        }

        int metaLength = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4));
        if (metaLength <= 0 || metaLength > MaxMetadataSize || 4 + metaLength > payload.Length)
        {
            throw new InvalidDataException($"Invalid FileChunk metadata length: {metaLength}.");
        }

        FileChunkMetadata? meta = JsonSerializer.Deserialize<FileChunkMetadata>(
            payload.AsSpan(4, metaLength),
            FrameCodec.JsonOptions);

        if (meta is null)
        {
            throw new InvalidDataException("Failed to deserialize FileChunk metadata.");
        }

        if (string.IsNullOrWhiteSpace(meta.RequestId) ||
            string.IsNullOrWhiteSpace(meta.VisitId) ||
            string.IsNullOrWhiteSpace(meta.FileName) ||
            string.IsNullOrWhiteSpace(meta.FileCategory) ||
            string.IsNullOrWhiteSpace(meta.Sha256) ||
            meta.Sha256.Length != 64 ||
            !IsHexString(meta.Sha256))
        {
            throw new InvalidDataException("FileChunk metadata contains missing or invalid required fields.");
        }

        int dataOffset = 4 + metaLength;
        byte[] data = payload.Length == dataOffset ? [] : payload[dataOffset..];

        return new FileChunkPacket(
            meta.RequestId,
            meta.VisitId,
            meta.FileName,
            meta.FileCategory,
            meta.ChunkIndex,
            meta.TotalChunks,
            meta.TotalSize,
            meta.Sha256.ToLowerInvariant(),
            data);
    }

    private static bool IsHexString(string value)
    {
        foreach (char ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
