using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Mindy.Core.Protocol;
using Mindy.Core.Transport;

namespace Mindy.Core.Session;

public enum SessionState { Disconnected, Connecting, Ready, Closed }

public sealed record SessionLostInfo(ChannelRole Role, string Cause);

public sealed class StationConnectException(ChannelRole role, string reason, Exception? inner)
    : Exception($"{role} channel: {reason}", inner)
{
    public ChannelRole Role { get; } = role;
    public string Reason { get; } = reason;
}

/// <summary>
/// One logical connection to the station over its three TCP channels (GS §2). Persistent reader loops on all three
/// notice loss even while idle; the first failure (or <see cref="StopAsync"/>) tears everything down exactly once.
/// </summary>
public sealed class StationSession(StationOptions options, IStationConnector connector, TimeProvider time,
                                   ILogger<StationSession> logger, IdAllocator ids) : IAsyncDisposable
{
    private static readonly ChannelRole[] Roles = [ChannelRole.Command, ChannelRole.Ack, ChannelRole.Response];

    private readonly Lock _gate = new();
    private readonly SessionStats _stats = new();
    private SessionState _state = SessionState.Disconnected;
    private Connection? _current;
    private int _connectAttempt; // bumped by each connect and by StopAsync; a stale attempt never publishes
    private bool _disposed;

    // Task 6 allocates sequence/correlation ids here.
    private readonly IdAllocator _ids = ids;

    /// <summary>Raised once per lost session, after teardown, outside any lock. Never raised by <see cref="StopAsync"/>.</summary>
    public event Action<SessionLostInfo>? SessionLost;

    public SessionState State { get { lock (_gate) return _state; } }

    /// <summary>8 lowercase hex chars, new per successful connect; kept after the session closes.</summary>
    public string? SessionId { get { lock (_gate) return _current?.SessionId; } }

    /// <summary>Opens all three channels within one connect budget. False when already Connecting/Ready.</summary>
    /// <exception cref="StationConnectException">A channel was refused, failed or timed out; nothing stays open.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled, or <see cref="StopAsync"/> ran while connecting; nothing stays open.</exception>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    public async ValueTask<bool> ConnectAsync(CancellationToken ct)
    {
        SessionState previous;
        int attempt;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state is SessionState.Connecting or SessionState.Ready) return false;
            previous = _state;
            _state = SessionState.Connecting;
            attempt = ++_connectAttempt;
        }

        var sessionId = RandomNumberGenerator.GetHexString(8, lowercase: true);
        Stream[] streams;
        try
        {
            streams = await ConnectAllAsync(sessionId, ct);
        }
        catch
        {
            lock (_gate)
            {
                if (attempt == _connectAttempt) _state = previous;
            }
            throw;
        }

        var c = new Connection(sessionId, streams, time.GetTimestamp());
        lock (_gate)
        {
            if (attempt != _connectAttempt)
            {
                // StopAsync ran while we were connecting: nothing may come alive after it.
                foreach (var s in streams) s.Dispose();
                throw new OperationCanceledException("Session stopped while connecting.");
            }
            _current = c;
            _stats.Reset();
            _state = SessionState.Ready;
            // Started under the lock (Task.Run only queues) so Loops is set before anyone can see this connection,
            // and a loop failing at once cannot tear down before the state is Ready.
            c.Loops = [.. Roles.Select(role => Task.Run(() => ReadLoopAsync(c, role)))];
        }
        SessionLog.SessionReady(logger, sessionId);
        return true;
    }

    public SessionStatsSnapshot GetStats()
    {
        Connection? c;
        SessionState state;
        lock (_gate)
        {
            c = _current;
            state = _state;
        }
        return _stats.Snapshot(c?.SessionId, state == SessionState.Ready && c is not null ? time.GetElapsedTime(c.ConnectedAt) : null);
    }

    /// <summary>
    /// Closes the session (if any) and waits up to ShutdownTimeout for the reader loops. Idempotent.
    /// An in-flight <see cref="ConnectAsync"/> is invalidated: it disposes what it opened and throws OperationCanceledException.
    /// </summary>
    public ValueTask StopAsync() => StopAsync(dispose: false);

    public ValueTask DisposeAsync() => StopAsync(dispose: true);

    private async ValueTask StopAsync(bool dispose)
    {
        Connection? c;
        lock (_gate)
        {
            _disposed |= dispose;
            if (_state == SessionState.Connecting)
            {
                _connectAttempt++;
                _state = SessionState.Closed;
            }
            c = _current;
        }
        if (c is null) return;

        var stopped = Teardown(c, null, "stopped");
        try
        {
            await Task.WhenAll(c.Loops).WaitAsync(options.ShutdownTimeout, time);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            // A loop that does not finish in time is abandoned; its streams are already disposed.
        }
        if (stopped) SessionLog.SessionStopped(logger, c.SessionId);
    }

    private async Task<Stream[]> ConnectAllAsync(string sessionId, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(options.ConnectTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var tasks = Roles.Select(async role =>
        {
            try
            {
                var stream = await connector.ConnectAsync(role, linked.Token);
                SessionLog.ChannelConnected(logger, sessionId, role);
                return stream;
            }
            catch
            {
                linked.Cancel(); // the first failure cancels the rest
                throw;
            }
        }).ToArray();

        try
        {
            return await Task.WhenAll(tasks);
        }
        catch
        {
            foreach (var t in tasks)
                if (t.IsCompletedSuccessfully) t.Result.Dispose();

            // A real failure (not the cancellation it caused) names the role; otherwise it was the caller or the budget.
            var failed = Array.FindIndex(tasks, t => t.Exception?.InnerException is not (null or OperationCanceledException));
            Exception? inner = null;
            string reason;
            if (failed >= 0)
            {
                inner = tasks[failed].Exception!.InnerException!;
                reason = inner is SocketException { SocketErrorCode: SocketError.ConnectionRefused } ? "connection refused" : inner.Message;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                failed = Array.FindIndex(tasks, t => !t.IsCompletedSuccessfully);
                reason = string.Create(CultureInfo.InvariantCulture, $"timed out after {options.ConnectTimeout.TotalSeconds} s");
            }
            SessionLog.ConnectFailed(logger, sessionId, Roles[failed], reason, inner);
            throw new StationConnectException(Roles[failed], reason, inner);
        }
    }

    private async Task ReadLoopAsync(Connection c, ChannelRole role)
    {
        var token = c.Cts.Token;
        string cause;
        try
        {
            cause = role == ChannelRole.Command
                ? await WatchCommandChannelAsync(c.Streams[(int)role], token)
                : await ReadFramesAsync(c, role, token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return; // our own teardown: disposed streams fail in various ways
        }
        catch (StationProtocolException e)
        {
            cause = $"protocol error: {e.Error}";
        }
        catch (IOException e)
        {
            cause = $"socket error: {e.Message}";
        }
        catch (Exception e)
        {
            // A bug, not the station. Still tear down: a dead reader under a Ready session would turn every
            // later command into a misleading timeout.
            SessionLog.InternalError(logger, c.SessionId, role, e);
            cause = $"internal error: {e.Message}";
        }
        Teardown(c, role, cause);
    }

    /// <summary>The station never sends on the command channel (GS §2): a read only ends on close or stray bytes.</summary>
    private static async Task<string> WatchCommandChannelAsync(Stream stream, CancellationToken token)
    {
        var one = new byte[1];
        if (await stream.ReadAsync(one, token) == 0) return "closed by peer";
        throw new StationProtocolException(FrameError.UnexpectedData, "Station sent data on the command channel.");
    }

    private async Task<string> ReadFramesAsync(Connection c, ChannelRole role, CancellationToken token)
    {
        var reader = new FrameReader(c.Streams[(int)role]);
        while (await reader.ReadAsync(token) is { } frame)
        {
            if (role == ChannelRole.Ack) OnAckFrame(c, frame);
            else OnResponseFrame(c, frame);
        }
        return "closed by peer";
    }

    private void OnAckFrame(Connection c, StationFrame frame)
    {
        // GS §5.2: an ACK frame's payload is empty.
        if (frame.Payload.Length != 0)
            throw new StationProtocolException(FrameError.NonEmptyAckPayload, $"ACK frame carries {frame.Payload.Length} payload bytes.");
        // Task 6: match against the pending command.
    }

    private void OnResponseFrame(Connection c, StationFrame frame)
    {
        // Task 6: sequence continuity, decode, match against the pending command.
    }

    /// <summary>Runs at most once per connection. Returns false when the connection was already torn down.</summary>
    private bool Teardown(Connection c, ChannelRole? role, string cause)
    {
        if (Interlocked.Exchange(ref c.TornDown, 1) == 1) return false;
        lock (_gate)
        {
            if (_current == c) _state = SessionState.Closed;
        }
        c.Cts.Cancel();
        foreach (var s in c.Streams)
        {
            try { s.Dispose(); }
            catch (Exception) { /* closing anyway; nothing useful to do */ }
        }
        ResolvePendingOnTeardown(cause);
        if (role is not { } r) return true;

        SessionLog.SessionLost(logger, c.SessionId, r, cause);
        try
        {
            SessionLost?.Invoke(new SessionLostInfo(r, cause));
        }
        catch (Exception e)
        {
            // A subscriber's bug must not escape a reader loop.
            SessionLog.InternalError(logger, c.SessionId, r, e);
        }
        return true;
    }

    // Task 6: complete the pending command as OutcomeUnknown(SessionLost) with this cause.
    private void ResolvePendingOnTeardown(string cause) { }

    /// <summary>Everything belonging to one connect; loops of an old connection can never touch a newer one.</summary>
    private sealed class Connection(string sessionId, Stream[] streams, long connectedAt)
    {
        public string SessionId { get; } = sessionId;
        public Stream[] Streams { get; } = streams; // indexed by (int)ChannelRole
        public long ConnectedAt { get; } = connectedAt;
        public CancellationTokenSource Cts { get; } = new();
        public Task[] Loops = [];
        public int TornDown;
    }
}
