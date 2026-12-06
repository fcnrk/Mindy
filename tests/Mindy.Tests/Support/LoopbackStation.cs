using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Mindy.Core.Protocol;
using Mindy.Core.Transport;

namespace Mindy.Tests.Support;

/// <summary>
/// Fake ground station on three real loopback TCP ports (GS §2). Each command frame gets an ACK echoing its sequence with an
/// empty payload (GS §5), then the <see cref="SimulatedSatellite"/> reply in a response frame whose sequence counts up from 1
/// since start (GS §5–6). No delays, no duplicate-sequence suppression.
/// </summary>
internal sealed class LoopbackStation : IAsyncDisposable
{
    private readonly TcpListener[] _listeners; // indexed by (int)ChannelRole
    private readonly SimulatedSatellite _satellite = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly List<TcpClient> _clients = [];
    private readonly List<Task> _loops = [];
    // Accepted streams per role in accept order: the nth command connection is paired with the nth ack and response
    // connection, so a later session never writes into an earlier session's (closed) socket.
    // ponytail: assumes every client session opens all three channels; a partial connect would skew later pairings.
    private readonly List<NetworkStream>[] _streams = [[], [], []];
    private int _connections, _commands;
    private uint _responseSequence;

    private LoopbackStation(TcpListener[] listeners) => _listeners = listeners;

    public bool SendAck { get; set; } = true;
    public bool DropReplies { get; set; }
    public Dictionary<byte, byte[]> MetricValues => _satellite.MetricValues;

    public int CommandPort => Port(ChannelRole.Command);
    public int AckPort => Port(ChannelRole.Ack);
    public int ResponsePort => Port(ChannelRole.Response);
    public int ConnectionsAccepted => Volatile.Read(ref _connections);
    public int CommandsReceived => Volatile.Read(ref _commands);

    /// <summary>The three port options pointing at this station.</summary>
    public string[] Args => PortArgs(CommandPort, AckPort, ResponsePort);

    public static string[] PortArgs(int command, int ack, int response) =>
    [
        "--command-port", command.ToString(CultureInfo.InvariantCulture),
        "--ack-port", ack.ToString(CultureInfo.InvariantCulture),
        "--response-port", response.ToString(CultureInfo.InvariantCulture),
    ];

    public static Task<LoopbackStation> StartAsync(int commandPort = 0, int ackPort = 0, int responsePort = 0)
    {
        var listeners = new[] { commandPort, ackPort, responsePort }.Select(p => new TcpListener(IPAddress.Loopback, p)).ToArray();
        foreach (var l in listeners) l.Start();
        var station = new LoopbackStation(listeners);
        lock (station._gate)
            foreach (var role in Enum.GetValues<ChannelRole>())
                station._loops.Add(Task.Run(() => station.AcceptLoopAsync(role)));
        return Task.FromResult(station);
    }

    /// <summary>Three ports that were just free and now have no listener (for "station down" tests).</summary>
    public static async Task<(int Command, int Ack, int Response)> ReservePortsAsync()
    {
        var s = await StartAsync();
        var ports = (s.CommandPort, s.AckPort, s.ResponsePort);
        await s.StopAsync();
        return ports;
    }

    /// <summary>Closes the listeners and every accepted socket.</summary>
    public async Task StopAsync()
    {
        _stop.Cancel();
        foreach (var l in _listeners) l.Stop();
        Task[] loops;
        lock (_gate)
        {
            foreach (var c in _clients) c.Dispose();
            loops = [.. _loops];
        }
        await Task.WhenAll(loops);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private int Port(ChannelRole role) => ((IPEndPoint)_listeners[(int)role].LocalEndpoint).Port;

    private async Task AcceptLoopAsync(ChannelRole role)
    {
        try
        {
            while (true)
            {
                var client = await _listeners[(int)role].AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                var stream = client.GetStream();
                lock (_gate)
                {
                    if (_stop.IsCancellationRequested)
                    {
                        client.Dispose(); // accepted while StopAsync was closing the others
                        return;
                    }
                    _clients.Add(client);
                    var generation = _streams[(int)role].Count;
                    _streams[(int)role].Add(stream);
                    if (role == ChannelRole.Command) _loops.Add(Task.Run(() => CommandLoopAsync(stream, generation)));
                }
            }
        }
        catch { /* stopped: listener closed or token cancelled */ }
    }

    private async Task CommandLoopAsync(NetworkStream stream, int generation)
    {
        try
        {
            var reader = new FrameReader(stream);
            while (await reader.ReadAsync(_stop.Token) is { } frame)
            {
                Interlocked.Increment(ref _commands);
                if (SendAck)
                    await (await PairedAsync(ChannelRole.Ack, generation)).WriteAsync(StationFrameCodec.Encode(frame.Sequence, NowMs(), []), _stop.Token);
                if (DropReplies) continue;
                var reply = _satellite.Process(frame.Payload);
                var seq = Interlocked.Increment(ref _responseSequence);
                await (await PairedAsync(ChannelRole.Response, generation)).WriteAsync(StationFrameCodec.Encode(seq, NowMs(), reply), _stop.Token);
            }
        }
        catch { /* client went away or station stopped; a test that needed this loop fails on its own timeout */ }
    }

    /// <summary>The generation-th stream of a role. Its accept can trail the command frame: poll (5 s real-time cap).</summary>
    private async Task<NetworkStream> PairedAsync(ChannelRole role, int generation)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (_gate)
                if (_streams[(int)role].Count > generation) return _streams[(int)role][generation];
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"{role} channel never connected.");
            await Task.Delay(1, _stop.Token);
        }
    }

    private static ulong NowMs() => (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
