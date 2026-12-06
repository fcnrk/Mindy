using System.Buffers.Binary;

namespace Mindy.Tests.Support;

/// <summary>Hand-built satellite packets (sync, type, length, payload, sum8); independent of the production codec.</summary>
internal static class TestPackets
{
    public static byte[] Packet(byte type, byte[] payload)
    {
        var p = new byte[4 + payload.Length];
        p[0] = 0x7E;
        p[1] = type;
        p[2] = (byte)payload.Length;
        payload.CopyTo(p, 3);
        byte sum = 0;
        for (var i = 1; i < p.Length - 1; i++) sum += p[i];
        p[^1] = sum;
        return p;
    }

    private static byte[] Corr(uint c)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, c);
        return b;
    }

    public static byte[] Pong(uint corr) => Packet(0x81, Corr(corr));
    public static byte[] Metric(uint corr, byte metricId, byte[] valueLe) =>
        Packet(0x82, [.. Corr(corr), metricId, .. valueLe]);
    public static byte[] Error(uint corr, byte code) => Packet(0xFF, [.. Corr(corr), code]);
}
