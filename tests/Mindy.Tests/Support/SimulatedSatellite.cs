using System.Buffers.Binary;

namespace Mindy.Tests.Support;

/// <summary>
/// Answers satellite packets the way satellite.c / handlers.c do: PING → PONG (same correlation id); GET_METRIC → METRIC_RESPONSE,
/// or ERROR(corr, UNKNOWN_METRIC) when the id is not in <see cref="MetricValues"/>; anything malformed → ERROR(0, BAD_PACKET).
/// Built with <see cref="TestPackets"/>, independent of the production codec.
/// </summary>
internal sealed class SimulatedSatellite
{
    private const byte UnknownMetric = 1, BadPacket = 2; // protocol.h error_code_t

    /// <summary>Metric id → little-endian value bytes (satellite byte_order.h, widths from metrics.h).</summary>
    public Dictionary<byte, byte[]> MetricValues { get; } = new()
    {
        [0x01] = BitConverter.GetBytes(21.5f),        // OBC temperature, float32
        [0x02] = BitConverter.GetBytes((ushort)3712), // battery voltage mV, uint16
        [0x03] = BitConverter.GetBytes(3600u),        // uptime s, uint32
        [0x04] = BitConverter.GetBytes((ushort)2),    // reset count, uint16
    };

    public byte[] Process(byte[] packet)
    {
        // frame.c frame_decode: overhead 4 (sync, type, length, checksum), sync 0x7E, exact length, sum8 checksum.
        if (packet.Length < 4 || packet[0] != 0x7E || packet.Length != 4 + packet[2]) return TestPackets.Error(0, BadPacket);
        byte sum = 0;
        for (var i = 1; i < packet.Length - 1; i++) sum += packet[i];
        if (sum != packet[^1]) return TestPackets.Error(0, BadPacket);

        var payload = packet.AsSpan(3, packet[2]);
        switch (packet[1])
        {
            case 0x01 when payload.Length == 4: // handle_ping
                return TestPackets.Pong(BinaryPrimitives.ReadUInt32LittleEndian(payload));
            case 0x02 when payload.Length == 5: // handle_get_metric
                var corr = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                return MetricValues.TryGetValue(payload[4], out var value)
                    ? TestPackets.Metric(corr, payload[4], value)
                    : TestPackets.Error(corr, UnknownMetric);
            default: // wrong payload length or unknown type (satellite.c dispatch_command)
                return TestPackets.Error(0, BadPacket);
        }
    }
}
