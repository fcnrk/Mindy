using System.Buffers.Binary;
using System.IO.Pipelines;
using Mindy.Core.Protocol;
using Mindy.Core.Transport;

namespace Mindy.Tests.Support;

/// <summary>
/// Fake station behind <see cref="IStationConnector"/>: each connect gets two pipes (station→client, client→station).
/// Station-side helpers act on the most recent connection of a role. Test thread only on the station side.
/// </summary>
internal sealed class InMemoryStation : IStationConnector
{
    private static readonly TimeSpan HelperCap = TimeSpan.FromSeconds(5); // real-time guard against a hang

    private sealed record Channel(Pipe ToClient, Stream FromClient, DuplexStream Client);

    private readonly Lock _gate = new();
    private readonly Dictionary<ChannelRole, Channel> _latest = [];
    private readonly List<DuplexStream> _clientStreams = [];

    /// <summary>Runs before a connect succeeds: throw to refuse, await forever (honouring the token) to stall.</summary>
    public Func<ChannelRole, CancellationToken, Task>? OnConnect;

    private readonly TaskCompletionSource _commandWriteBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Applied to every later client write on the command channel.</summary>
    public WriteFault CommandWriteFault { get; set; }

    /// <summary>Completes once a client write is parked by <see cref="WriteFault.Block"/>.</summary>
    public Task CommandWriteBlocked => _commandWriteBlocked.Task.WaitAsync(HelperCap);

    public IReadOnlyList<DuplexStream> ClientStreams
    {
        get { lock (_gate) return [.. _clientStreams]; }
    }

    public async ValueTask<Stream> ConnectAsync(ChannelRole role, CancellationToken ct)
    {
        if (OnConnect is { } hook) await hook(role, ct);
        var toClient = new Pipe();
        var toStation = new Pipe();
        var client = new DuplexStream(toClient.Reader.AsStream(), toStation.Writer.AsStream(),
            role == ChannelRole.Command ? WriteCommandAsync : null);
        lock (_gate)
        {
            _latest[role] = new Channel(toClient, toStation.Reader.AsStream(), client);
            _clientStreams.Add(client);
        }
        return client;
    }

    private async ValueTask WriteCommandAsync(Stream to, ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        switch (CommandWriteFault)
        {
            case WriteFault.FailAfterPartial:
                await to.WriteAsync(buffer[..Math.Min(5, buffer.Length)], ct);
                throw new IOException("injected: connection reset after a partial write");
            case WriteFault.Block:
                _commandWriteBlocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct); // only the caller's token ends it
                break;
        }
        await to.WriteAsync(buffer, ct);
    }

    /// <summary>Reads the next command frame the client wrote and parses its satellite packet (satellite protocol.h layout).</summary>
    public async Task<(uint Sequence, uint CorrelationId, byte Type, byte? MetricId)> ReadCommandAsync()
    {
        using var cap = new CancellationTokenSource(HelperCap);
        var frame = await new FrameReader(Get(ChannelRole.Command).FromClient).ReadAsync(cap.Token)
            ?? throw new EndOfStreamException("Client closed the command channel.");
        var p = frame.Payload; // sync, type, length, payload (correlation LE [, metric id]), checksum
        return (frame.Sequence, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(3)), p[1], p[2] > 4 ? p[7] : null);
    }

    public Task SendAckAsync(uint sequence, ulong stationMs = 1_000) =>
        SendRawAsync(ChannelRole.Ack, StationFrameCodec.Encode(sequence, stationMs, []));

    public Task SendResponseAsync(byte[] satellitePacket, uint responseSequence, ulong stationMs = 2_000) =>
        SendRawAsync(ChannelRole.Response, StationFrameCodec.Encode(responseSequence, stationMs, satellitePacket));

    public async Task SendRawAsync(ChannelRole role, byte[] bytes)
    {
        using var cap = new CancellationTokenSource(HelperCap);
        await Get(role).ToClient.Writer.WriteAsync(bytes, cap.Token);
    }

    /// <summary>EOF towards the client on that role.</summary>
    public void Close(ChannelRole role) => Get(role).ToClient.Writer.Complete();

    /// <summary>The client's pending or next read on that role throws <paramref name="ex"/>.</summary>
    public void FailNextRead(ChannelRole role, Exception ex) => Get(role).Client.FailNextRead(ex);

    private Channel Get(ChannelRole role)
    {
        lock (_gate) return _latest.TryGetValue(role, out var c) ? c : throw new InvalidOperationException($"{role} never connected.");
    }
}
