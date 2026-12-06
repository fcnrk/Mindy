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
    private SessionState _state = SessionState.Disconnected;
    private Connection? _current;
    private int _connectAttempt; // bumped by each connect and by StopAsync; a stale attempt never publishes
    private bool _disposed;

    private readonly IdAllocator _ids = ids;
    private PendingCommand? _lastCompleted; // only the most recent: a reply to it is "late", not "unmatched"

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
        var sessionId = RandomNumberGenerator.GetHexString(8, lowercase: true);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state is SessionState.Connecting or SessionState.Ready) return false;
            previous = _state;
            _state = SessionState.Connecting;
            attempt = ++_connectAttempt;
        }
        SessionLog.StateChanged(logger, sessionId, previous, SessionState.Connecting);

        Stream[] streams;
        try
        {
            streams = await ConnectAllAsync(sessionId, ct);
        }
        catch
        {
            bool reverted;
            lock (_gate)
            {
                reverted = attempt == _connectAttempt;
                if (reverted) _state = previous;
            }
            if (reverted) SessionLog.StateChanged(logger, sessionId, SessionState.Connecting, previous);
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
            _state = SessionState.Ready;
            // Started under the lock (Task.Run only queues) so Loops is set before anyone can see this connection,
            // and a loop failing at once cannot tear down before the state is Ready.
            c.Loops = [.. Roles.Select(role => Task.Run(() => ReadLoopAsync(c, role)))];
        }
        SessionLog.StateChanged(logger, sessionId, SessionState.Connecting, SessionState.Ready);
        SessionLog.SessionReady(logger, sessionId);
        return true;
    }

    /// <summary>
    /// Sends one command and waits for its outcome. Never throws for station or satellite behaviour: every path ends in a
    /// <see cref="CommandResult"/>. Only a matching satellite reply is success; an ACK alone never is (OUT-003, OUT-005).
    /// </summary>
    public async Task<CommandResult> SendAsync(SatelliteCommand command, CancellationToken ct)
    {
        if (command is SatelliteCommand.GetMetric g && !Metrics.TryGet((byte)g.Metric, out _))
            return Rejected(SessionId, NotSent(command, NotSentReason.InvalidCommand), $"undefined metric {g.Metric}");
        Connection? c;
        lock (_gate) c = _state == SessionState.Ready ? _current : null;
        if (c is null) return Rejected(null, NotSent(command, NotSentReason.NotConnected), "not connected"); // before ids.Next(): no ids consumed
        if (ct.IsCancellationRequested) return Rejected(c.SessionId, NotSent(command, NotSentReason.Cancelled), "cancelled");

        var (seq, corr) = _ids.Next();
        byte[] frame;
        try
        {
            var packet = command switch
            {
                SatelliteCommand.GetMetric m => SatellitePacketCodec.EncodeGetMetric(corr, m.Metric),
                _ => SatellitePacketCodec.EncodePing(corr),
            };
            frame = StationFrameCodec.Encode(seq, (ulong)time.GetUtcNow().ToUnixTimeMilliseconds(), packet);
        }
        catch (Exception e)
        {
            // A bug, not the caller: still a result, never an exception.
            SessionLog.InternalError(logger, c.SessionId, "encoder", e);
            return Rejected(c.SessionId, NotSent(command, NotSentReason.InvalidCommand) with { Detail = e.Message }, "encoder error");
        }

        var pending = new PendingCommand(seq, corr, command, time);
        if (Interlocked.CompareExchange(ref c.Pending, pending, null) != null)
            return Rejected(c.SessionId, new CommandResult(Outcome.Busy, command), "another command is in flight");

        // Pairs with Teardown (TornDown set, then Pending read): one of the two always sees the other.
        if (Volatile.Read(ref c.TornDown) == 1)
        {
            Interlocked.CompareExchange(ref c.Pending, null, pending);
            return Rejected(c.SessionId, NotSent(command, NotSentReason.NotConnected), "session closed");
        }

        CommandResult result;
        ITimer? ackDeadline = null, replyDeadline = null;
        CancellationTokenRegistration cancelled = default;
        try
        {
            if (await WriteAsync(c, pending, frame, ct))
            {
                // TMO-002: both deadlines run from write completion. Callbacks capture this command, never c.Pending,
                // so a late callback cannot touch a newer command.
                pending.MarkWritten(time.GetTimestamp());
                SessionLog.CommandFrameSent(logger, c.SessionId, seq, corr, frame.Length);
                ackDeadline = time.CreateTimer(_ => OnAckDeadline(c, pending), null, options.AckTimeout, Timeout.InfiniteTimeSpan);
                replyDeadline = time.CreateTimer(_ => OnReplyDeadline(c, pending), null, options.ResponseTimeout, Timeout.InfiniteTimeSpan);
                SessionLog.DeadlinesArmed(logger, c.SessionId, seq, options.AckTimeout.TotalMilliseconds, options.ResponseTimeout.TotalMilliseconds);
                // cancelled after the write → outcome unknown, the session stays open; a reply is then late.
                cancelled = ct.Register(() => pending.TryComplete(p => p.Result(Outcome.OutcomeUnknown) with
                {
                    UnknownCause = UnknownCause.Cancelled,
                    Detail = "cancelled after the write",
                }));
                SessionLog.CommandWritten(logger, c.SessionId, Describe(command), seq, corr);
            }
            result = await pending.Task;
        }
        finally
        {
            ackDeadline?.Dispose();
            replyDeadline?.Dispose();
            cancelled.Dispose();
            Volatile.Write(ref _lastCompleted, pending);
            Interlocked.CompareExchange(ref c.Pending, null, pending);
        }

        c.Stats.Record(result); // c's own stats: a command finishing after a reconnect never counts in the new session
        SessionLog.CommandCompleted(logger, c.SessionId, seq, corr, result.Outcome.ToString(),
            result.UnknownCause is { } cause ? (result.Detail is null ? cause.ToString() : $"{cause}: {result.Detail}") : result.Detail,
            result.ReplyTime?.TotalMilliseconds);
        return result;
    }

    /// <summary>
    /// Writes one frame within WriteTimeout. False when the write did not complete: the command is then resolved
    /// OutcomeUnknown and the session torn down, since part of the frame may be on the wire (OUT-005, CON-003).
    /// </summary>
    private async Task<bool> WriteAsync(Connection c, PendingCommand pending, byte[] frame, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(options.WriteTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var stream = c.Streams[(int)ChannelRole.Command];
            LogFrame(c, ChannelRole.Command, "out", frame);
            await stream.WriteAsync(frame, linked.Token);
            await stream.FlushAsync(linked.Token);
            return true;
        }
        catch (Exception e)
        {
            var (cause, detail) = ct.IsCancellationRequested ? (UnknownCause.Cancelled, "cancelled during the write")
                : timeout.IsCancellationRequested ? (UnknownCause.WriteFailed, "write timed out")
                : (UnknownCause.WriteFailed, e.Message);
            pending.TryComplete(p => p.Result(Outcome.OutcomeUnknown) with { UnknownCause = cause, Detail = detail });
            Teardown(c, ChannelRole.Command, cause == UnknownCause.Cancelled ? "write cancelled" : $"write failed: {detail}");
            return false;
        }
    }

    /// <summary>The ACK deadline only records the miss; the command keeps waiting for its reply (docs/decisions.md).</summary>
    private void OnAckDeadline(Connection c, PendingCommand pending)
    {
        if (!pending.MarkAckTimedOut()) return;
        c.Stats.AckTimeout();
        SessionLog.AckTimedOut(logger, c.SessionId, pending.Sequence, pending.CorrelationId, options.AckTimeout.TotalMilliseconds);
    }

    /// <summary>No reply in time: outcome unknown, session stays open; a reply after this is late (OUT-005, OUT-006).</summary>
    private void OnReplyDeadline(Connection c, PendingCommand pending)
    {
        var timedOut = pending.TryComplete(p => p.Result(Outcome.OutcomeUnknown) with
        {
            UnknownCause = UnknownCause.Timeout,
            Detail = string.Create(CultureInfo.InvariantCulture, $"no reply within {options.ResponseTimeout.TotalSeconds} s"),
        });
        if (timedOut)
            SessionLog.ResponseTimedOut(logger, c.SessionId, pending.Sequence, pending.CorrelationId, options.ResponseTimeout.TotalMilliseconds);
    }

    private static CommandResult NotSent(SatelliteCommand command, NotSentReason reason) =>
        new(Outcome.NotSent, command) { NotSentReason = reason };

    private CommandResult Rejected(string? sessionId, CommandResult result, string reason)
    {
        SessionLog.SendRejected(logger, sessionId, result.Outcome.ToString(), reason);
        return result;
    }

    private void LogFrame(Connection c, ChannelRole role, string direction, ReadOnlySpan<byte> frame)
    {
        if (options.LogFrameBytes) SessionLog.FrameBytes(logger, c.SessionId, role, direction, Convert.ToHexString(frame));
    }

    private static string Describe(SatelliteCommand command) => command switch
    {
        SatelliteCommand.GetMetric m => $"GET_METRIC {m.Metric}",
        _ => "PING",
    };

    public SessionStatsSnapshot GetStats()
    {
        Connection? c;
        SessionState state;
        lock (_gate)
        {
            c = _current;
            state = _state;
        }
        if (c is null) return new SessionStats().Snapshot(null, null);
        return c.Stats.Snapshot(c.SessionId, state == SessionState.Ready ? time.GetElapsedTime(c.ConnectedAt) : null);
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
        bool abandonedConnect;
        lock (_gate)
        {
            _disposed |= dispose;
            abandonedConnect = _state == SessionState.Connecting;
            if (abandonedConnect)
            {
                _connectAttempt++;
                _state = SessionState.Closed;
            }
            c = _current;
        }
        if (abandonedConnect) SessionLog.StateChanged(logger, null, SessionState.Connecting, SessionState.Closed);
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
                SessionLog.ConnectAttempt(logger, sessionId, role, options.Host, options.Port(role));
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
            SessionLog.InternalError(logger, c.SessionId, $"{role} channel", e);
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
        while (true)
        {
            // Any frame error, a bad CRC included, propagates and ends the session (GS-005): a corrupted length would
            // leave the reader at an unknown boundary, so no frame after it can be trusted.
            if (await reader.ReadAsync(token) is not { } f) return "closed by peer";
            SessionLog.FrameReceived(logger, c.SessionId, role, f.Sequence, f.Payload.Length, f.TimestampMs);
            // A frame that passed every check re-encodes to exactly the bytes read (GS §4), so no copy is kept.
            if (options.LogFrameBytes) LogFrame(c, role, "in", StationFrameCodec.Encode(f.Sequence, f.TimestampMs, f.Payload));
            if (role == ChannelRole.Ack) OnAckFrame(c, f);
            else OnResponseFrame(c, f);
        }
    }

    private void OnAckFrame(Connection c, StationFrame frame)
    {
        // GS §5.2: an ACK frame's payload is empty.
        if (frame.Payload.Length != 0)
            throw new StationProtocolException(FrameError.NonEmptyAckPayload, $"ACK frame carries {frame.Payload.Length} payload bytes.");
        // GS §5.2: the ACK echoes the command frame's sequence and carries the antenna-send time.
        // The just-completed command still counts: its ACK may trail its reply (the station forwards both independently).
        var p = Volatile.Read(ref c.Pending) is { } pending && pending.Sequence == frame.Sequence ? pending
            : Volatile.Read(ref _lastCompleted) is { } done && done.Sequence == frame.Sequence ? done
            : null;
        if (p is not null)
        {
            var latency = p.MarkAcked(frame.TimestampMs, time.GetTimestamp());
            SessionLog.AckReceived(logger, c.SessionId, p.Sequence, p.CorrelationId, latency?.TotalMilliseconds ?? 0);
            return;
        }
        c.Stats.UnmatchedAck();
        SessionLog.UnmatchedAck(logger, c.SessionId, frame.Sequence);
    }

    private void OnResponseFrame(Connection c, StationFrame frame)
    {
        // GS §6: response frames carry their own incrementing sequence; the first after connect is the baseline.
        // The baseline only moves forward, so a repeated or older frame cannot make a frame already seen look missing.
        if (c.LastResponseSeq is not { } last) c.LastResponseSeq = frame.Sequence;
        else
        {
            // Forward distance modulo 2^32: 1 is the next frame, 2..2^31 a gap; 0 (repeat) or beyond 2^31 (older) is out of order.
            uint distance = unchecked(frame.Sequence - last);
            if (distance is >= 1 and <= 0x80000000u)
            {
                if (distance >= 2)
                {
                    long missed = distance - 1;
                    c.Stats.MissedResponseFrames(missed);
                    SessionLog.MissedResponseFrames(logger, c.SessionId, missed, frame.Sequence);
                }
                c.LastResponseSeq = frame.Sequence;
            }
            else SessionLog.ResponseSequenceOutOfOrder(logger, c.SessionId, last, frame.Sequence);
        }

        // Inner packet errors are skipped; the session continues (SAT-005).
        var error = SatellitePacketCodec.TryDecodeReply(frame.Payload, out var decoded);
        if (error == PacketError.UndefinedType)
        {
            // Well-formed, but a type protocol.h does not define (the mock emits one periodically): not ours to interpret.
            c.Stats.UnsolicitedPacket();
            SessionLog.UnsolicitedPacket(logger, c.SessionId, frame.Sequence, $"0x{frame.Payload[1]:X2}", frame.Payload[2]);
            return;
        }
        if (error is { } invalid)
        {
            c.Stats.InvalidPacket();
            SessionLog.InvalidPacket(logger, c.SessionId, frame.Sequence, invalid);
            return;
        }
        var reply = decoded!;
        SessionLog.ReplyDecoded(logger, c.SessionId, frame.Sequence, reply.CorrelationId, reply.GetType().Name);
        if (reply is ErrorReply { CorrelationId: 0 } unattributed) // satellite handlers.c: no correlation to answer
        {
            c.Stats.UnattributedError();
            SessionLog.UnattributedError(logger, c.SessionId, unattributed.Code, SatellitePacketCodec.ErrorName(unattributed.Code));
            return;
        }

        var target = Volatile.Read(ref c.Pending) is { } p && p.CorrelationId == reply.CorrelationId ? p : null;
        if (target is null)
        {
            if (Volatile.Read(ref _lastCompleted) is { } done && done.CorrelationId == reply.CorrelationId)
                SessionLog.LateReply(logger, c.SessionId, done.Sequence, done.CorrelationId);
            else
                Unmatched(c, reply);
            return;
        }
        if (!Fits(target.Command, reply))
        {
            Unmatched(c, reply);
            return;
        }

        var completed = target.TryComplete(pc => reply switch
        {
            ErrorReply e => pc.Result(Outcome.SatelliteError, frame.TimestampMs) with
            {
                SatelliteErrorCode = e.Code,
                Detail = SatellitePacketCodec.ErrorName(e.Code),
            },
            MetricReply m => pc.Result(Outcome.Success, frame.TimestampMs) with
            {
                Metric = Metrics.TryGet((byte)m.Metric, out var info) ? new MetricReading(info, m.Value) : null,
            },
            _ => pc.Result(Outcome.Success, frame.TimestampMs),
        });
        if (!completed) SessionLog.LateReply(logger, c.SessionId, target.Sequence, target.CorrelationId);
    }

    private void Unmatched(Connection c, SatelliteReply reply)
    {
        c.Stats.UnmatchedReply();
        SessionLog.UnmatchedReply(logger, c.SessionId, reply.GetType().Name, reply.CorrelationId);
    }

    /// <summary>OUT-003: the reply type (and metric id) must answer the command; ERROR answers any command.</summary>
    private static bool Fits(SatelliteCommand command, SatelliteReply reply) => (command, reply) switch
    {
        (_, ErrorReply) => true,
        (SatelliteCommand.Ping, PongReply) => true,
        (SatelliteCommand.GetMetric g, MetricReply m) => m.Metric == g.Metric,
        _ => false,
    };

    /// <summary>Runs at most once per connection. Returns false when the connection was already torn down.</summary>
    private bool Teardown(Connection c, ChannelRole? role, string cause)
    {
        if (Interlocked.Exchange(ref c.TornDown, 1) == 1) return false;
        SessionState? closedFrom = null;
        lock (_gate)
        {
            if (_current == c && _state != SessionState.Closed)
            {
                closedFrom = _state;
                _state = SessionState.Closed;
            }
        }
        if (closedFrom is { } from) SessionLog.StateChanged(logger, c.SessionId, from, SessionState.Closed);
        c.Cts.Cancel();
        foreach (var s in c.Streams)
        {
            try { s.Dispose(); }
            catch (Exception) { /* closing anyway; nothing useful to do */ }
        }
        try
        {
            // Name the channel so the operator sees what failed, e.g. "response channel closed by peer".
            ResolvePendingOnTeardown(c, role is { } lost ? $"{lost.ToString().ToLowerInvariant()} channel {cause}" : cause);
        }
        catch (Exception e)
        {
            // A bug here must not stop SessionLost from being raised.
            SessionLog.InternalError(logger, c.SessionId, "teardown", e);
        }
        if (role is not { } r) return true;

        SessionLog.SessionLost(logger, c.SessionId, r, cause);
        try
        {
            SessionLost?.Invoke(new SessionLostInfo(r, cause));
        }
        catch (Exception e)
        {
            // A subscriber's bug must not escape a reader loop.
            SessionLog.InternalError(logger, c.SessionId, "SessionLost handler", e);
        }
        return true;
    }

    /// <summary>OUT-005: a command written on this connection (and only this one) can no longer be answered.</summary>
    private static void ResolvePendingOnTeardown(Connection c, string cause) =>
        Volatile.Read(ref c.Pending)?.TryComplete(p => p.Result(Outcome.OutcomeUnknown) with
        {
            UnknownCause = UnknownCause.SessionLost,
            Detail = cause,
        });

    /// <summary>Everything belonging to one connect; loops of an old connection can never touch a newer one.</summary>
    private sealed class Connection(string sessionId, Stream[] streams, long connectedAt)
    {
        public string SessionId { get; } = sessionId;
        public Stream[] Streams { get; } = streams; // indexed by (int)ChannelRole
        public long ConnectedAt { get; } = connectedAt;
        public CancellationTokenSource Cts { get; } = new();
        public SessionStats Stats { get; } = new(); // per connection: GetStats reports the current one
        public Task[] Loops = [];
        public int TornDown;
        public PendingCommand? Pending; // the one command in flight on this connection
        public uint? LastResponseSeq;   // response loop only
    }
}
