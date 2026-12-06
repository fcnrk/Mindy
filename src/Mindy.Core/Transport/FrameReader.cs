using Mindy.Core.Protocol;

namespace Mindy.Core.Transport;

/// <summary>A frame on the wire violated GS §4 (or the stream ended mid-frame).</summary>
public sealed class StationProtocolException(FrameError error, string message) : Exception(message)
{
    public FrameError Error { get; } = error;
}

/// <summary>
/// Reads station frames (GS §4) from a byte stream. TCP is a stream (GS §2), so reads may split or
/// coalesce frames; each read loops until the requested byte count arrives. Not thread-safe.
/// </summary>
public sealed class FrameReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[StationFrameCodec.MaxFrameSize];

    /// <summary>
    /// Null = clean EOF at a frame boundary. Throws <see cref="StationProtocolException"/> on any frame error; IOException
    /// passes through. After any exception the stream position is unknown, so the caller must stop reading.
    /// </summary>
    public async ValueTask<StationFrame?> ReadAsync(CancellationToken ct)
    {
        const int h = StationFrameCodec.HeaderSize;
        var got = await stream.ReadAtLeastAsync(_buffer.AsMemory(0, h), h, throwOnEndOfStream: false, ct);
        if (got == 0) return null;
        if (got < h) throw new StationProtocolException(FrameError.TruncatedFrame, $"Stream ended after {got} of {h} header bytes.");

        // Validate the header (incl. length bound) before reading the body; never resync on magic.
        if (StationFrameCodec.ValidateHeader(_buffer.AsSpan(0, h), out var seq, out var ts, out var n) is { } err)
            throw new StationProtocolException(err, $"Invalid frame header: {err}.");

        var rest = n + StationFrameCodec.CrcSize;
        got = await stream.ReadAtLeastAsync(_buffer.AsMemory(h, rest), rest, throwOnEndOfStream: false, ct);
        if (got < rest) throw new StationProtocolException(FrameError.TruncatedFrame, $"Stream ended after {got} of {rest} body bytes.");

        if (!StationFrameCodec.CrcMatches(_buffer.AsSpan(0, h + rest)))
            throw new StationProtocolException(FrameError.BadCrc, "Frame CRC mismatch.");
        return new StationFrame(seq, ts, _buffer.AsSpan(h, n).ToArray());
    }
}
