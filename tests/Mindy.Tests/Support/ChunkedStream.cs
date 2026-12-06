namespace Mindy.Tests.Support;

/// <summary>Read-only stream serving data in fixed chunk sizes (one chunk per read, at most the caller's buffer), then EOF.</summary>
internal sealed class ChunkedStream : Stream
{
    private readonly byte[] _data;
    private readonly int[] _chunks;
    private int _pos, _chunkIndex;

    public ChunkedStream(byte[] data, int chunk) : this(data, [chunk]) { }

    /// <summary>Chunk sizes are used in order; the last one repeats.</summary>
    public ChunkedStream(byte[] data, params int[] chunks)
    {
        _data = data;
        _chunks = chunks;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_pos >= _data.Length || buffer.Length == 0) return 0;
        var size = _chunks[Math.Min(_chunkIndex++, _chunks.Length - 1)];
        var n = Math.Min(Math.Min(size, buffer.Length), _data.Length - _pos);
        _data.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(Read(buffer.Span));

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
