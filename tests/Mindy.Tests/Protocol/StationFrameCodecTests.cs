using System.Globalization;
using Mindy.Core.Protocol;
using Xunit;

namespace Mindy.Tests.Protocol;

// Vectors: GS §8.1 and §8.2; CRC check value GS §4.
public class StationFrameCodecTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    private const string Gs82Frame = "47 53 01 00 00 00 2A 00 00 01 9B 76 DA A8 00 00 06 01 02 03 04 05 06 79 00 EF 8A";

    [Fact]
    public void Crc_CheckValue() =>
        Assert.Equal(0xCBF43926u, System.IO.Hashing.Crc32.HashToUInt32("123456789"u8));

    [Fact]
    public void Encode_AckExample_MatchesGs81() =>
        Assert.Equal(Hex("47 53 01 00 00 00 2A 00 00 01 9B 76 DA A8 57 00 00 56 15 3A 8C"),
                     StationFrameCodec.Encode(42, 1767225600087, []));

    [Fact]
    public void Encode_PayloadExample_MatchesGs82() =>
        Assert.Equal(Hex(Gs82Frame),
                     StationFrameCodec.Encode(42, 1767225600000, Hex("01 02 03 04 05 06")));

    [Fact]
    public void ValidateHeader_Gs82_ReturnsFields()
    {
        var f = Hex("47 53 01 00 00 00 2A 00 00 01 9B 76 DA A8 00 00 06");
        Assert.Null(StationFrameCodec.ValidateHeader(f, out var seq, out var ts, out var len));
        Assert.Equal((42u, 1767225600000ul, 6), (seq, ts, len));
    }

    [Theory]
    [InlineData("48 53 01 00000000 0000000000000000 0000", FrameError.BadMagic)]
    [InlineData("47 53 02 00000000 0000000000000000 0000", FrameError.BadVersion)]
    [InlineData("47 53 01 00000000 0000000000000000 0101", FrameError.PayloadTooLarge)] // 257
    [InlineData("47 53 01 00000000 0000000000000000 FFFF", FrameError.PayloadTooLarge)]
    public void ValidateHeader_Rejects(string header, FrameError expected) =>
        Assert.Equal(expected, StationFrameCodec.ValidateHeader(Hex(header), out _, out _, out _));

    [Fact]
    public void ValidateHeader_Accepts256()
    {
        Assert.Null(StationFrameCodec.ValidateHeader(Hex("47 53 01 00000000 0000000000000000 0100"), out _, out _, out var len));
        Assert.Equal(256, len);
    }

    [Fact]
    public void Encode_Rejects257BytePayload() =>
        Assert.Throws<ArgumentException>(() => StationFrameCodec.Encode(1, 0, new byte[257]));

    [Fact]
    public void CrcMatches_DetectsCorruption()
    {
        var f = StationFrameCodec.Encode(7, 1, [1, 2, 3]);
        Assert.True(StationFrameCodec.CrcMatches(f));
        f[18] ^= 0xFF;
        Assert.False(StationFrameCodec.CrcMatches(f));
    }

    [Fact]
    public void Encode_IsCultureIndependent()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal(Hex(Gs82Frame),
                         StationFrameCodec.Encode(42, 1767225600000, Hex("01 02 03 04 05 06")));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }
}
