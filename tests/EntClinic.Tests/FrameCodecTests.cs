using System.Text;
using EntClinic.Protocol;

namespace EntClinic.Tests;

public sealed class FrameCodecTests
{
    [Theory]
    [InlineData(MsgType.Command)]
    [InlineData(MsgType.Response)]
    [InlineData(MsgType.Event)]
    [InlineData(MsgType.FileChunk)]
    public async Task EncodeAndDecode_AllMsgTypes_RoundTripsExactPayload(MsgType msgType)
    {
        byte[] payload = msgType == MsgType.FileChunk
            ? [0x01, 0x02, 0xFE, 0xFF, 0x00, 0x7A]
            : Encoding.UTF8.GetBytes("{\"action\":\"PING\",\"msg\":\"hello\"}");

        using var ms = new MemoryStream();
        await FrameCodec.WriteFrameAsync(ms, new PacketFrame(msgType, payload));
        ms.Position = 0;

        PacketFrame? decoded = await FrameCodec.ReadFrameAsync(ms);

        Assert.NotNull(decoded);
        Assert.Equal(msgType, decoded.MsgType);
        Assert.Equal(payload, decoded.Payload);
    }

    [Fact]
    public async Task Encode_UsesBigEndianLengthPrefixAndOneByteMsgType()
    {
        byte[] payload = Encoding.UTF8.GetBytes("ABC");
        byte[] raw = FrameCodec.Encode(new PacketFrame(MsgType.Command, payload));

        Assert.Equal(5 + payload.Length, raw.Length);
        Assert.Equal(0x00, raw[0]);
        Assert.Equal(0x00, raw[1]);
        Assert.Equal(0x00, raw[2]);
        Assert.Equal(0x03, raw[3]);
        Assert.Equal((byte)MsgType.Command, raw[4]);
        Assert.Equal(payload, raw[5..]);

        using var ms = new MemoryStream(raw);
        PacketFrame? decoded = await FrameCodec.ReadFrameAsync(ms);
        Assert.NotNull(decoded);
        Assert.Equal(payload, decoded.Payload);
    }

    [Fact]
    public async Task ReadFrameAsync_StickyPacket_DecodesAllFramesInOrder()
    {
        var frames = new[]
        {
            new PacketFrame(MsgType.Command, Encoding.UTF8.GetBytes("{\"n\":1}")),
            new PacketFrame(MsgType.Response, Encoding.UTF8.GetBytes("{\"n\":2}")),
            new PacketFrame(MsgType.Event, Encoding.UTF8.GetBytes("{\"n\":3}")),
            new PacketFrame(MsgType.FileChunk, [10, 20, 30, 40])
        };

        using var ms = new MemoryStream();
        foreach (PacketFrame f in frames)
        {
            byte[] encoded = FrameCodec.Encode(f);
            ms.Write(encoded, 0, encoded.Length);
        }
        ms.Position = 0;

        foreach (PacketFrame expected in frames)
        {
            PacketFrame? actual = await FrameCodec.ReadFrameAsync(ms);
            Assert.NotNull(actual);
            Assert.Equal(expected.MsgType, actual.MsgType);
            Assert.Equal(expected.Payload, actual.Payload);
        }

        Assert.Null(await FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public async Task ReadFrameAsync_PartialReadOneByteAtATime_DecodesIntact()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"patient\":\"BN-01\",\"note\":\"Partial read test\"}");
        byte[] encoded = FrameCodec.Encode(new PacketFrame(MsgType.Command, payload));
        using var slowStream = new OneByteAtATimeStream(encoded);

        PacketFrame? decoded = await FrameCodec.ReadFrameAsync(slowStream);

        Assert.NotNull(decoded);
        Assert.Equal(MsgType.Command, decoded.MsgType);
        Assert.Equal(payload, decoded.Payload);
    }

    [Fact]
    public async Task ReadFrameAsync_TruncatedStream_ThrowsEndOfStreamException()
    {
        byte[] encoded = FrameCodec.Encode(new PacketFrame(MsgType.Command, Encoding.UTF8.GetBytes("123456")));
        byte[] truncated = encoded[..7];
        using var ms = new MemoryStream(truncated);

        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public async Task ReadFrameAsync_InvalidMsgType_ThrowsInvalidDataException()
    {
        byte[] bad = [0x00, 0x00, 0x00, 0x01, 0x99, 0x41];
        using var ms = new MemoryStream(bad);

        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public void Encode_ExceedsMaxPayloadSize_ThrowsInvalidDataException()
    {
        byte[] oversized = new byte[FrameCodec.MaxPayloadSize + 1];
        Assert.Throws<InvalidDataException>(() => FrameCodec.Encode(new PacketFrame(MsgType.FileChunk, oversized)));
    }

    [Fact]
    public async Task ReadFrameAsync_DeclaredLengthExceedsMax_ThrowsInvalidDataException()
    {
        // Header claims 0x02000000 (32 MB > MaxPayloadSize 16 MB)
        byte[] header = [0x02, 0x00, 0x00, 0x00, (byte)MsgType.Command];
        using var ms = new MemoryStream(header);

        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public async Task ReadFrameAsync_CombinedStickyAndArbitraryChunkSplits_DecodesAllFrames()
    {
        var frames = new[]
        {
            new PacketFrame(MsgType.Command, Encoding.UTF8.GetBytes("{\"step\":1,\"msg\":\"first\"}")),
            new PacketFrame(MsgType.Event, Encoding.UTF8.GetBytes("{\"step\":2,\"msg\":\"second\"}")),
            new PacketFrame(MsgType.FileChunk, new byte[300])
        };

        using var combined = new MemoryStream();
        foreach (PacketFrame frame in frames)
        {
            byte[] encoded = FrameCodec.Encode(frame);
            combined.Write(encoded, 0, encoded.Length);
        }

        using var splitStream = new FixedChunkReadStream(combined.ToArray(), chunkSize: 3);
        foreach (PacketFrame expected in frames)
        {
            PacketFrame? actual = await FrameCodec.ReadFrameAsync(splitStream);
            Assert.NotNull(actual);
            Assert.Equal(expected.MsgType, actual.MsgType);
            Assert.Equal(expected.Payload, actual.Payload);
        }

        Assert.Null(await FrameCodec.ReadFrameAsync(splitStream));
    }

    private sealed class FixedChunkReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - _position);
            data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class OneByteAtATimeStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
