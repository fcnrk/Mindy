using Mindy.Core.Protocol;
using Mindy.Core.Transport;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Transport;

public class FrameReaderTests
{
    private static async Task<FrameError> ErrorOf(byte[] bytes)
    {
        var r = new FrameReader(new ChunkedStream(bytes, chunk: 1000));
        var ex = await Assert.ThrowsAsync<StationProtocolException>(async () => await r.ReadAsync(TestContext.Current.CancellationToken));
        return ex.Error;
    }

    [Fact]
    public async Task ReadsFrameDeliveredOneByteAtATime()
    {
        var f = StationFrameCodec.Encode(5, 9, [1, 2, 3]);
        var r = new FrameReader(new ChunkedStream(f, chunk: 1));
        var frame = await r.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal((5u, 9ul), (frame!.Value.Sequence, frame.Value.TimestampMs));
        Assert.Equal(new byte[] { 1, 2, 3 }, frame.Value.Payload);
        Assert.Null(await r.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadsThreeCoalescedFramesInOrder()
    {
        var all = new List<byte>();
        for (uint i = 1; i <= 3; i++) all.AddRange(StationFrameCodec.Encode(i, i * 10, [(byte)i]));
        var r = new FrameReader(new ChunkedStream(all.ToArray(), chunk: 10_000));
        for (uint i = 1; i <= 3; i++)
        {
            var f = await r.ReadAsync(TestContext.Current.CancellationToken);
            Assert.Equal((i, i * 10ul), (f!.Value.Sequence, f.Value.TimestampMs));
            Assert.Equal(new[] { (byte)i }, f.Value.Payload);
        }
        Assert.Null(await r.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(20)]
    public async Task ReadsFrameSplitAtBoundary(int split)
    {
        var f = StationFrameCodec.Encode(7, 8, [1, 2, 3]);
        var r = new FrameReader(new ChunkedStream(f, split, f.Length));
        var frame = await r.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(7u, frame!.Value.Sequence);
        Assert.Equal(new byte[] { 1, 2, 3 }, frame.Value.Payload);
        Assert.Null(await r.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EofMidHeader_ThrowsTruncated() =>
        Assert.Equal(FrameError.TruncatedFrame, await ErrorOf(StationFrameCodec.Encode(1, 1, [1, 2, 3])[..10]));

    [Fact]
    public async Task EofMidPayload_ThrowsTruncated() =>
        Assert.Equal(FrameError.TruncatedFrame, await ErrorOf(StationFrameCodec.Encode(1, 1, [1, 2, 3])[..19]));

    [Fact]
    public async Task EmptyStream_ReturnsNull() =>
        Assert.Null(await new FrameReader(new ChunkedStream([], chunk: 1)).ReadAsync(TestContext.Current.CancellationToken));

    [Fact]
    public async Task OversizedLength_ThrowsBeforeReadingBody()
    {
        var f = StationFrameCodec.Encode(1, 1, []);
        var header = f[..17];
        header[15] = 0x01; header[16] = 0x01; // length 257
        Assert.Equal(FrameError.PayloadTooLarge, await ErrorOf(header));
    }

    [Theory]
    [InlineData(FrameError.BadMagic)]
    [InlineData(FrameError.BadVersion)]
    [InlineData(FrameError.BadCrc)]
    public async Task InvalidFrame_Throws(FrameError e)
    {
        var f = StationFrameCodec.Encode(1, 1, [1, 2, 3]);
        var i = e switch { FrameError.BadMagic => 0, FrameError.BadVersion => 2, _ => f.Length - 1 };
        f[i] ^= 0xFF;
        Assert.Equal(e, await ErrorOf(f));
    }

    [Fact]
    public async Task MaxPayload256_IsRead()
    {
        var payload = new byte[256];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)i;
        var r = new FrameReader(new ChunkedStream(StationFrameCodec.Encode(1, 1, payload), chunk: 100));
        Assert.Equal(payload, (await r.ReadAsync(TestContext.Current.CancellationToken))!.Value.Payload);
    }

    [Fact]
    public async Task BadCrc_ThenValidFrame_ReaderStaysAligned()
    {
        var bad = StationFrameCodec.Encode(1, 1, [1, 2, 3]);
        bad[^1] ^= 0xFF;
        var r = new FrameReader(new ChunkedStream([.. bad, .. StationFrameCodec.Encode(2, 2, [4, 5])], chunk: 1000));
        var ex = await Assert.ThrowsAsync<StationProtocolException>(async () => await r.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(FrameError.BadCrc, ex.Error);
        var good = await r.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2u, good!.Value.Sequence);
        Assert.Equal(new byte[] { 4, 5 }, good.Value.Payload);
    }
}
