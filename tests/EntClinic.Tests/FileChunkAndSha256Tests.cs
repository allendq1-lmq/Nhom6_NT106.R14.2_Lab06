using System.Security.Cryptography;
using EntClinic.Protocol;

namespace EntClinic.Tests;

public sealed class FileChunkAndSha256Tests
{
    [Fact]
    public void FileChunkPacket_EncodeAndDecode_PreservesMetadataAndBinaryData()
    {
        byte[] chunkData = new byte[FileChunkPacket.DefaultChunkSize];
        RandomNumberGenerator.Fill(chunkData);
        string hash = Sha256Helper.ComputeHex(chunkData);

        var chunk = new FileChunkPacket(
            RequestId: "req-12345",
            VisitId: "visit-001",
            FileName: "endoscopy_01.png",
            FileCategory: "endoscopy",
            ChunkIndex: 2,
            TotalChunks: 10,
            TotalSize: chunkData.LongLength * 10,
            Sha256: hash,
            Data: chunkData);

        byte[] payload = chunk.ToPayload();
        FileChunkPacket decoded = FileChunkPacket.FromPayload(payload);

        Assert.Equal(chunk.RequestId, decoded.RequestId);
        Assert.Equal(chunk.VisitId, decoded.VisitId);
        Assert.Equal(chunk.FileName, decoded.FileName);
        Assert.Equal(chunk.FileCategory, decoded.FileCategory);
        Assert.Equal(chunk.ChunkIndex, decoded.ChunkIndex);
        Assert.Equal(chunk.TotalChunks, decoded.TotalChunks);
        Assert.Equal(chunk.TotalSize, decoded.TotalSize);
        Assert.Equal(chunk.Sha256, decoded.Sha256);
        Assert.Equal(chunk.Data, decoded.Data);
    }

    [Fact]
    public async Task Sha256Helper_ComputeFileHexAsync_MatchesByteArrayHash()
    {
        byte[] data = new byte[128 * 1024];
        RandomNumberGenerator.Fill(data);
        string tempPath = Path.Combine(Path.GetTempPath(), $"ent_sha_{Guid.NewGuid():N}.bin");

        try
        {
            await File.WriteAllBytesAsync(tempPath, data);
            string expected = Sha256Helper.ComputeHex(data);
            string actual = await Sha256Helper.ComputeFileHexAsync(tempPath);

            Assert.Equal(expected, actual);
            Assert.Equal(64, actual.Length);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
