namespace Mindy.Tests.Support;

/// <summary>Honoured by <see cref="InMemoryStation"/> on the command channel's write side (Task 7).</summary>
internal enum WriteFault { None, FailAfterPartial, Block }

/// <summary>
/// Client end of an in-memory channel: reads from one stream, writes to another (through <paramref name="writer"/> when given,
/// so the station can inject write faults). Disposing disposes both.
/// </summary>
internal sealed class DuplexStream(Stream read, Stream write, Func<Stream, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? writer = null) : Stream
{
    private readonly TaskCompletionSource<int> _readFault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public bool Disposed => Volatile.Read(ref _disposed) == 1;

    /// <summary>The pending (or next) read throws <paramref name="ex"/>.</summary>
    public void FailNextRead(Exception ex) => _readFault.TrySetException(ex);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var data = read.ReadAsync(buffer, cancellationToken).AsTask();
        return await await Task.WhenAny(data, _readFault.Task);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        writer?.Invoke(write, buffer, cancellationToken) ?? write.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            read.Dispose();
            write.Dispose();
        }
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
    public override void Flush() => write.Flush();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
