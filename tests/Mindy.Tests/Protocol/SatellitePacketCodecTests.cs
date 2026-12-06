using Xunit;
using Mindy.Core.Protocol;
using Mindy.Tests.Support;
using static Mindy.Tests.Support.HexUtil;

namespace Mindy.Tests.Protocol;

public class SatellitePacketCodecTests
{
    private const uint Corr = 0x01020304;

    [Fact]
    public void EncodePing_MatchesVector() =>
        Assert.Equal(Hex("7E 01 04 04 03 02 01 0F"), SatellitePacketCodec.EncodePing(Corr));

    [Fact]
    public void EncodeGetMetric_Battery_MatchesVector() =>
        Assert.Equal(Hex("7E 02 05 04 03 02 01 02 13"), SatellitePacketCodec.EncodeGetMetric(Corr, MetricId.BatteryVoltage));

    [Fact]
    public void Decode_Pong()
    {
        Assert.Null(SatellitePacketCodec.TryDecodeReply(Hex("7E 81 04 04 03 02 01 8F"), out var r));
        Assert.Equal(new PongReply(Corr), r);
    }

    [Fact]
    public void Decode_MetricBattery3712()
    {
        Assert.Null(SatellitePacketCodec.TryDecodeReply(Hex("7E 82 07 04 03 02 01 02 80 0E 23"), out var r));
        Assert.Equal(new MetricReply(Corr, MetricId.BatteryVoltage, 3712), r);
    }

    [Fact]
    public void Decode_Error_UnknownMetric()
    {
        Assert.Null(SatellitePacketCodec.TryDecodeReply(Hex("7E FF 05 04 03 02 01 01 0F"), out var r));
        Assert.Equal(new ErrorReply(Corr, 1), r);
        Assert.Equal("UNKNOWN_METRIC", SatellitePacketCodec.ErrorName(1));
        Assert.Equal("BAD_PACKET", SatellitePacketCodec.ErrorName(2));
        Assert.Null(SatellitePacketCodec.ErrorName(9));
    }

    private static byte[] Corr4 => Hex("04 03 02 01");

    public static TheoryData<string, byte[], PacketError> Rejects()
    {
        var badSync = TestPackets.Pong(Corr); badSync[0] = 0x7F;
        var badSum = TestPackets.Pong(Corr); badSum[^1] = 0x90;
        return new()
        {
            { "too short", Hex("7E 81 04"), PacketError.TooShort },
            { "bad sync", badSync, PacketError.BadSync },
            { "trailing byte", [.. TestPackets.Pong(Corr), 0x00], PacketError.LengthMismatch },
            { "bad checksum", badSum, PacketError.BadChecksum },
            { "command type", TestPackets.Packet(0x01, Corr4), PacketError.UnexpectedType },
            { "unknown type", TestPackets.Packet(0x42, Corr4), PacketError.UndefinedType },
            { "pong 5 bytes", TestPackets.Packet(0x81, [1, 2, 3, 4, 5]), PacketError.BadPayloadLength },
            { "metric wrong width", TestPackets.Metric(Corr, 0x02, [1, 2, 3, 4]), PacketError.BadPayloadLength },
            { "error 4 bytes", TestPackets.Packet(0xFF, Corr4), PacketError.BadPayloadLength },
            { "unknown metric", TestPackets.Metric(Corr, 0x09, [1, 2]), PacketError.UnknownMetric },
        };
    }

    [Theory]
    [MemberData(nameof(Rejects))]
    public void Decode_Rejects(string name, byte[] packet, PacketError expected)
    {
        var actual = SatellitePacketCodec.TryDecodeReply(packet, out var reply);
        Assert.True(actual == expected, $"{name}: expected {expected}, got {actual}");
        Assert.Null(reply);
    }

    [Fact]
    public void Decode_UndefinedType_IsUndefinedType()
    {
        Assert.Equal(PacketError.UndefinedType, SatellitePacketCodec.TryDecodeReply(TestPackets.Packet(0x90, [0xAE, 0x01, 0x00, 0x00]), out var r));
        Assert.Null(r);
    }

    [Fact]
    public void Decode_CommandTypeEcho_IsUnexpectedType()
    {
        Assert.Equal(PacketError.UnexpectedType, SatellitePacketCodec.TryDecodeReply(TestPackets.Packet(0x01, Corr4), out var r));
        Assert.Null(r);
    }
}
