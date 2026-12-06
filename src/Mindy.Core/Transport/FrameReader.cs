using Mindy.Core.Protocol;

namespace Mindy.Core.Transport;

/// <summary>A frame on the wire violated GS §4 (or the stream ended mid-frame).</summary>
public sealed class StationProtocolException(FrameError error, string message, uint? sequence = null) : Exception(message)
{
    public FrameError Error { get; } = error;

    /// <summary>The header's sequence when the header itself was valid (BadCrc); unverified, for logs only.</summary>
    public uint? Sequence { get; } = sequence;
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
    /// passes through. Only after <see cref="FrameError.BadCrc"/> may the caller read on: the bad frame was fully consumed.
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

        // The whole frame is consumed before this check, so after BadCrc the stream is still at a frame boundary.
        if (!StationFrameCodec.CrcMatches(_buffer.AsSpan(0, h + rest)))
            throw new StationProtocolException(FrameError.BadCrc, "Frame CRC mismatch.", seq);
        return new StationFrame(seq, ts, _buffer.AsSpan(h, n).ToArray());
    }
}
