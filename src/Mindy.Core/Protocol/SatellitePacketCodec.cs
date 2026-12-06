using System.Buffers.Binary;

namespace Mindy.Core.Protocol;

/// <summary>Packet types (satellite protocol.h).</summary>
public enum PacketType : byte { Ping = 0x01, GetMetric = 0x02, Pong = 0x81, MetricResponse = 0x82, Error = 0xFF }

/// <summary>
/// Why a satellite packet was rejected. <see cref="UnexpectedType"/>: a command type (protocol.h) came back.
/// <see cref="UndefinedType"/>: a well-formed packet whose type protocol.h does not define at all.
/// </summary>
public enum PacketError { TooShort, BadSync, LengthMismatch, BadChecksum, UnexpectedType, BadPayloadLength, UnknownMetric, UndefinedType }

public abstract record SatelliteReply(uint CorrelationId);
public sealed record PongReply(uint CorrelationId) : SatelliteReply(CorrelationId);
public sealed record MetricReply(uint CorrelationId, MetricId Metric, double Value) : SatelliteReply(CorrelationId);
public sealed record ErrorReply(uint CorrelationId, byte Code) : SatelliteReply(CorrelationId);

/// <summary>
/// Satellite packet: sync(1) type(1) length(1) payload(n) checksum(1) (satellite frame.h/frame.c).
/// Checksum = sum of type, length and payload bytes mod 256. Multi-byte fields are little-endian (byte_order.h).
/// Payload starts with a 4-byte correlation ID (protocol.h).
/// </summary>
public static class SatellitePacketCodec
{
    public const byte Sync = 0x7E; // satellite frame.h FRAME_SYNC_BYTE: start-of-packet marker
    private const int Overhead = 4; // satellite frame.h FRAME_OVERHEAD: sync + type + length + checksum
    private const int CorrSize = 4; // satellite protocol.h CORRELATION_ID_SIZE

    public static byte[] EncodePing(uint correlationId) => Encode(PacketType.Ping, correlationId, []);

    public static byte[] EncodeGetMetric(uint correlationId, MetricId metric) =>
        Encode(PacketType.GetMetric, correlationId, [(byte)metric]);

    private static byte[] Encode(PacketType type, uint correlationId, ReadOnlySpan<byte> extra)
    {
        var len = CorrSize + extra.Length;
        var p = new byte[Overhead + len];
        p[0] = Sync;
        p[1] = (byte)type;
        p[2] = (byte)len;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(3), correlationId);
        extra.CopyTo(p.AsSpan(3 + CorrSize));
        p[^1] = Checksum(p.AsSpan(1, p.Length - 2));
        return p;
    }

    private static byte Checksum(ReadOnlySpan<byte> bytes)
    {
        byte sum = 0;
        foreach (var b in bytes) sum += b;
        return sum;
    }

    /// <summary>Returns null on success (reply set), otherwise the reason and reply = null.</summary>
    public static PacketError? TryDecodeReply(ReadOnlySpan<byte> packet, out SatelliteReply? reply)
    {
        reply = null;
        if (packet.Length < Overhead) return PacketError.TooShort;
        if (packet[0] != Sync) return PacketError.BadSync;
        if (packet.Length != Overhead + packet[2]) return PacketError.LengthMismatch;
        if (Checksum(packet[1..^1]) != packet[^1]) return PacketError.BadChecksum;

        var payload = packet.Slice(3, packet[2]);
        switch ((PacketType)packet[1])
        {
            case PacketType.Pong:
                if (payload.Length != CorrSize) return PacketError.BadPayloadLength;
                reply = new PongReply(BinaryPrimitives.ReadUInt32LittleEndian(payload));
                return null;
            case PacketType.MetricResponse:
                // payload: corr(4) metric_id(1) value(width)
                if (payload.Length < CorrSize + 1) return PacketError.BadPayloadLength;
                if (!Metrics.TryGet(payload[CorrSize], out var info)) return PacketError.UnknownMetric;
                if (payload.Length != CorrSize + 1 + info.Width) return PacketError.BadPayloadLength;
                reply = new MetricReply(BinaryPrimitives.ReadUInt32LittleEndian(payload), info.Id,
                    Metrics.Decode(info.Id, payload[(CorrSize + 1)..]));
                return null;
            case PacketType.Error:
                // payload: corr(4) error_code(1)
                if (payload.Length != CorrSize + 1) return PacketError.BadPayloadLength;
                reply = new ErrorReply(BinaryPrimitives.ReadUInt32LittleEndian(payload), payload[CorrSize]);
                return null;
            case PacketType.Ping or PacketType.GetMetric:
                return PacketError.UnexpectedType;
            default:
                return PacketError.UndefinedType;
        }
    }

    /// <summary>Error codes from protocol.h.</summary>
    public static string? ErrorName(byte code) => code switch
    {
        1 => "UNKNOWN_METRIC",
        2 => "BAD_PACKET",
        _ => null,
    };
}
