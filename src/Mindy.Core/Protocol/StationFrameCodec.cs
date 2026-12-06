using System.Buffers.Binary;
using System.IO.Hashing;

namespace Mindy.Core.Protocol;

/// <summary>A decoded ground station frame (GS §4).</summary>
public readonly record struct StationFrame(uint Sequence, ulong TimestampMs, byte[] Payload);

/// <summary>Why a station frame was rejected.</summary>
public enum FrameError { BadMagic, BadVersion, PayloadTooLarge, BadCrc, TruncatedFrame, NonEmptyAckPayload, UnexpectedData }

/// <summary>
/// Ground station outer frame (GS §4): magic(2) version(1) sequence(4) timestamp(8) length(2) payload(n) crc32(4).
/// All multi-byte fields are big-endian (GS §3).
/// </summary>
public static class StationFrameCodec
{
    public const int HeaderSize = 17;  // GS §4: 2+1+4+8+2
    public const int CrcSize = 4;      // GS §4
    public const int MaxPayload = 256; // GS §4
    public const int MaxFrameSize = HeaderSize + MaxPayload + CrcSize; // 277

    private const byte Magic0 = 0x47;  // GS §4: 'G'
    private const byte Magic1 = 0x53;  // GS §4: 'S'
    private const byte Version = 0x01; // GS §4

    public static byte[] Encode(uint sequence, ulong timestampMs, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentException($"Payload of {payload.Length} bytes exceeds {MaxPayload}.", nameof(payload));

        var frame = new byte[HeaderSize + payload.Length + CrcSize];
        frame[0] = Magic0;
        frame[1] = Magic1;
        frame[2] = Version;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), sequence);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(7), timestampMs);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(15), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        // GS §4: CRC-32/IEEE over everything before the CRC field, written big-endian.
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(HeaderSize + payload.Length),
            Crc32.HashToUInt32(frame.AsSpan(0, HeaderSize + payload.Length)));
        return frame;
    }

    /// <summary>Checks magic, then version, then length, in that order. Header must be exactly 17 bytes.</summary>
    public static FrameError? ValidateHeader(ReadOnlySpan<byte> header, out uint sequence, out ulong timestampMs, out int payloadLength)
    {
        sequence = 0;
        timestampMs = 0;
        payloadLength = 0;
        if (header.Length != HeaderSize) throw new ArgumentException($"Header must be {HeaderSize} bytes.", nameof(header));
        if (header[0] != Magic0 || header[1] != Magic1) return FrameError.BadMagic;
        if (header[2] != Version) return FrameError.BadVersion;
        var len = BinaryPrimitives.ReadUInt16BigEndian(header[15..]);
        if (len > MaxPayload) return FrameError.PayloadTooLarge;
        sequence = BinaryPrimitives.ReadUInt32BigEndian(header[3..]);
        timestampMs = BinaryPrimitives.ReadUInt64BigEndian(header[7..]);
        payloadLength = len;
        return null;
    }

    /// <summary>frame = header + payload + CRC.</summary>
    public static bool CrcMatches(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < HeaderSize + CrcSize) return false;
        var body = frame[..^CrcSize];
        return Crc32.HashToUInt32(body) == BinaryPrimitives.ReadUInt32BigEndian(frame[^CrcSize..]);
    }
}
