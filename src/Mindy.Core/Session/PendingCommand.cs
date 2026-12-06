namespace Mindy.Core.Session;

/// <summary>
/// The one command in flight. Mutable state is guarded by a small lock that is never held across I/O or await;
/// the result is set exactly once through <see cref="TryComplete"/> (OUT-006).
/// </summary>
internal sealed class PendingCommand(uint sequence, uint correlationId, SatelliteCommand command, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<CommandResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ackSeen;
    private ulong _ackStationMs;
    private long _ackTimestamp;
    private bool _ackTimedOut;
    private long? _writeCompletedTimestamp;

    public uint Sequence { get; } = sequence;
    public uint CorrelationId { get; } = correlationId;
    public SatelliteCommand Command { get; } = command;
    public Task<CommandResult> Task => _tcs.Task;

    public void MarkWritten(long timestamp)
    {
        lock (_gate) _writeCompletedTimestamp = timestamp;
    }

    /// <summary>First ACK wins (GS §5.2: station antenna-send time). Returns the client ACK latency, if the write completed.</summary>
    public TimeSpan? MarkAcked(ulong stationMs, long timestamp)
    {
        lock (_gate)
        {
            if (!_ackSeen)
            {
                _ackSeen = true;
                _ackStationMs = stationMs;
                _ackTimestamp = timestamp;
            }
            return AckLatency();
        }
    }

    /// <summary>True when this call recorded the miss: not acked, not yet complete, not already recorded.</summary>
    public bool MarkAckTimedOut()
    {
        lock (_gate)
        {
            if (_ackSeen || _ackTimedOut || _tcs.Task.IsCompleted) return false;
            _ackTimedOut = true;
            return true;
        }
    }

    /// <summary>Builds the result under the lock and sets it. False when a result was already set (the caller is late).</summary>
    public bool TryComplete(Func<PendingCommand, CommandResult> build)
    {
        lock (_gate)
        {
            // Continuations run asynchronously, so nothing runs under this lock but build.
            return !_tcs.Task.IsCompleted && _tcs.TrySetResult(build(this));
        }
    }

    /// <summary>The fields every result carries. <paramref name="responseStationMs"/> is the reply frame's station time.</summary>
    public CommandResult Result(Outcome outcome, ulong? responseStationMs = null)
    {
        lock (_gate) // re-entered from TryComplete's build
        {
            var now = time.GetTimestamp();
            return new CommandResult(outcome, Command)
            {
                Sequence = Sequence,
                CorrelationId = CorrelationId,
                AckSeen = _ackSeen,
                AckTimedOut = _ackTimedOut,
                AckLatency = AckLatency(),
                // Only a reply has a reply time; for an unanswered command it would just measure the wait.
                ReplyTime = outcome is Outcome.Success or Outcome.SatelliteError && _writeCompletedTimestamp is { } w
                    ? time.GetElapsedTime(w, now)
                    : null,
                StationRoundTrip = _ackSeen && responseStationMs is { } r
                    ? TimeSpan.FromMilliseconds((long)r - (long)_ackStationMs)
                    : null,
            };
        }
    }

    private TimeSpan? AckLatency()
    {
        if (!_ackSeen || _writeCompletedTimestamp is not { } w) return null;
        var latency = time.GetElapsedTime(w, _ackTimestamp);
        return latency < TimeSpan.Zero ? TimeSpan.Zero : latency;
    }
}
